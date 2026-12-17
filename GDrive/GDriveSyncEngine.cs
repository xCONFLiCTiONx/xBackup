using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace xBackup.GDrive
{
    public sealed class GDriveEngineSnapshot
    {
        public bool IsConnected { get; init; }
        public bool IsSyncing { get; init; }
        public bool IsWatching { get; init; }
        public bool IsOffline { get; init; }
        public string StateLabel { get; init; } = "Not Connected";
        public string StatusDetail { get; init; } = "Ready";
        public string AccountEmail { get; init; } = "Not connected";
        public string AccountDisplayName { get; init; } = string.Empty;
        public long QuotaUsedBytes { get; init; }
        public long QuotaTotalBytes { get; init; }
        public int IndexedRemoteCount { get; init; }
        public long UploadedCount { get; init; }
        public long DownloadedCount { get; init; }
        public long RemoteDeletedCount { get; init; }
        public long LocalDeletedCount { get; init; }
        public long UpToDateCount { get; init; }
        public long SkippedCount { get; init; }
        public long ConflictSkippedCount { get; init; }
        public long ErrorCount { get; init; }
        public long BytesUploaded { get; init; }
        public double ProgressPercent { get; init; }
        public bool IsIndeterminate { get; init; }
        public DateTime? LastSyncUtc { get; init; }
        public string LastSyncSummary { get; init; } = "Never run";
        public DriveQuotaSnapshot? ApiQuota { get; init; }
    }

    /// <summary>
    /// Scan-once, MD5-deduplicated Google Drive offsite backup engine.
    /// - Scans remote Drive ONCE on startup (using bulk flat index on first run, Changes API deltas thereafter).
    /// - Never polls Google Drive on a timer while running.
    /// - Only re-scans deltas if network drops for >= 5 minutes or user manually clicks Sync/Rescan.
    /// - Watches local folders (including junction/symlink targets) and checks single-file remote MD5/mtime before uploading.
    /// </summary>
    public sealed class GDriveSyncEngine : IDisposable
    {
        private static readonly TimeSpan ReconnectRescanThreshold = TimeSpan.FromMinutes(5);
        private static readonly Regex ConflictArtifactRegex = new(@"\.conflict\d+(?:-(?:wal|shm|journal))?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private readonly GDriveSettings _settings;
        private readonly GDriveIndexStore _store;
        private readonly GoogleDriveApiClient _api;
        private readonly SemaphoreSlim _syncGate = new(1, 1);

        private enum WatchAction
        {
            Upsert,
            Delete,
            Rename
        }

        private sealed record PendingWatchItem(
            WatchAction Action,
            GDriveFolderMapping Mapping,
            string FullPath,
            string RelPath,
            string? OldRelPath,
            DateTime DueUtc);

        private readonly List<(FileSystemWatcher Watcher, SymlinkWatchTarget Target)> _watchers = [];
        private readonly ConcurrentDictionary<string, PendingWatchItem> _pendingWatchEvents = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, DateTime> _suppressWatcherUntilUtc = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, CancellationTokenSource> _activeUploadCtsByPath = new(StringComparer.OrdinalIgnoreCase);

        private CancellationTokenSource? _engineCts;
        private CancellationTokenSource? _activeSyncCts;
        private Task? _debounceWorkerTask;
        private Task? _remotePollWorkerTask;

        private bool _isRunning;
        private bool _isSyncing;
        private bool _isWatcherPaused;
        private bool _isOffline;
        private DateTime? _offlineSinceUtc;
        private bool _startupReconcileDone;
        private volatile bool _pendingReconnectCatchup;
        private readonly ManualResetEventSlim _onlineEvent;

        private string _accountEmail = "Not connected";
        private string _accountDisplayName = string.Empty;
        private long _quotaUsed;
        private long _quotaTotal;
        private string _statusDetail = "Ready";
        private double _progressPct;
        private bool _isIndeterminate;

        private long _uploaded;
        private long _downloaded;
        private long _remoteDeleted;
        private long _localDeleted;
        private long _upToDate;
        private long _skipped;
        private long _conflicts;
        private long _errors;
        private long _bytesUploaded;

        public GDriveSettings Settings => _settings;
        public GDriveIndexStore IndexStore => _store;
        public GoogleDriveApiClient ApiClient => _api;
        public bool IsConnected => _api.IsConnected;
        public bool IsSyncing => _isSyncing;
        public bool IsWatcherActive => _isRunning && !_isWatcherPaused && _settings.EnableRealtimeWatcher;
        public bool IsWatcherPaused => _isWatcherPaused;

        public event Action<string, string>? OnLog;
        public event Action<GDriveEngineSnapshot>? OnStatusChanged;

        public GDriveSyncEngine(GDriveSettings settings)
        {
            _settings = settings;
            _store = new GDriveIndexStore();
            var quotaTracker = new DriveQuotaTracker(settings);
            quotaTracker.OnThresholdAlert += (level, _, msg) =>
            {
                Log(level == DriveQuotaAlertLevel.Critical ? "ERROR" : "WARN", msg);
                EmitSnapshot();
            };
            _api = new GoogleDriveApiClient(quotaTracker, msg =>
            {
                Log("WARN", msg);
                EmitSnapshot();
            });
            _isOffline = !NetworkInterface.GetIsNetworkAvailable();
            if (_isOffline) _offlineSinceUtc = DateTime.UtcNow;
            _onlineEvent = new ManualResetEventSlim(!_isOffline);
        }

        public async Task StartAsync()
        {
            if (_isRunning) return;
            _isRunning = true;
            _engineCts = new CancellationTokenSource();

            NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
            SetupWatchers();
            StartDebounceWorker(_engineCts.Token);
            StartRemotePollWorker(_engineCts.Token);

            if (_settings.AutoConnectOnStartup && HasAnyCredentials(_settings))
            {
                var (ok, msg) = await ConnectAsync(_engineCts.Token).ConfigureAwait(false);
                if (ok && !_startupReconcileDone)
                {
                    _startupReconcileDone = true;
                    _ = Task.Run(() => RunReconcileAsync(forceFullRemoteBootstrap: false, triggerReason: "Startup scan-once sync"));
                }
                else if (!ok)
                {
                    Log("WARN", $"Google Drive startup auth skipped: {msg}");
                }
            }

            EmitSnapshot();
        }

        public void StopEngine()
        {
            if (!_isRunning) return;
            _isRunning = false;

            try { NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged; } catch { }
            try { _activeSyncCts?.Cancel(); } catch { }
            try { _engineCts?.Cancel(); } catch { }
            TeardownWatchers();
            EmitSnapshot();
        }

        public async Task<(bool Success, string Message)> ConnectAsync(CancellationToken ct = default)
        {
            UpdateProgress("Authenticating with Google Drive...", 0, indeterminate: true);
            var (ok, msg) = await _api.ConnectAsync(_settings, ct).ConfigureAwait(false);
            if (!ok)
            {
                _accountEmail = "Not connected";
                _accountDisplayName = string.Empty;
                UpdateProgress(msg, 0, indeterminate: false);
                EmitSnapshot();
                return (false, msg);
            }

            var info = await _api.GetAccountInfoAsync(ct).ConfigureAwait(false);
            if (info.IsAuthenticated)
            {
                _accountEmail = info.EmailAddress;
                _accountDisplayName = info.DisplayName;
                _quotaUsed = info.QuotaUsedBytes;
                _quotaTotal = info.QuotaTotalBytes;
                _store.SetMeta("account_email", info.EmailAddress);
                Log("INFO", $"Connected to Google Drive as {info.EmailAddress} ({FormatBytes(info.QuotaUsedBytes)} / {FormatBytes(info.QuotaTotalBytes)} used).");
            }
            else
            {
                _accountEmail = _api.IsReadOnlyApiKey ? "API Key (Read-Only)" : "Connected";
            }

            UpdateProgress("Connected to Google Drive", 0, indeterminate: false);
            EmitSnapshot();
            return (true, msg);
        }

        public void SignOut()
        {
            CancelActiveSync();
            _api.SignOut(_store);
            _accountEmail = "Not connected";
            _accountDisplayName = string.Empty;
            _quotaUsed = 0;
            _quotaTotal = 0;
            _startupReconcileDone = false;
            Log("INFO", "Signed out of Google Drive and cleared local token & index cache.");
            EmitSnapshot();
        }

        public void SetWatcherPaused(bool paused)
        {
            _isWatcherPaused = paused;
            if (paused)
            {
                TeardownWatchers();
                Log("INFO", "Google Drive real-time local watcher paused.");
            }
            else
            {
                SetupWatchers();
                Log("INFO", "Google Drive real-time local watcher resumed.");
            }
            EmitSnapshot();
        }

        public void RefreshWatchers()
        {
            if (!_isRunning || _isWatcherPaused) return;
            SetupWatchers();
            EmitSnapshot();
        }

        public void CancelActiveSync()
        {
            try { _activeSyncCts?.Cancel(); } catch { }
        }

        public async Task RunReconcileAsync(bool forceFullRemoteBootstrap, string triggerReason = "Manual sync", bool skipRemoteDeltaFetch = false)
        {
            if (!await _syncGate.WaitAsync(0).ConfigureAwait(false))
            {
                Log("INFO", "Google Drive sync is already in progress.");
                return;
            }

            _activeSyncCts = CancellationTokenSource.CreateLinkedTokenSource(_engineCts?.Token ?? CancellationToken.None);
            var ct = _activeSyncCts.Token;

            using var keepAwake = new KeepAwakeSession($"Google Drive Sync ({triggerReason})");

            try
            {
                _isSyncing = true;
                ResetRunCounters();
                Log("INFO", $"Starting Google Drive offsite sync ({triggerReason}, mode={_settings.Mode})...");

                if (!_api.IsConnected)
                {
                    var (ok, msg) = await ConnectAsync(ct).ConfigureAwait(false);
                    if (!ok)
                    {
                        Log("ERROR", $"Cannot sync Google Drive: {msg}");
                        UpdateProgress($"Auth failed: {msg}", 0, indeterminate: false);
                        return;
                    }
                }

                // 1. Fast remote index sync (full flat bulk scan only on first run or Force Rescan; delta changes otherwise)
                if (!skipRemoteDeltaFetch)
                {
                    var statusReporter = new Progress<string>(msg => UpdateProgress(msg, 0, indeterminate: true));
                    bool hasToken = !string.IsNullOrWhiteSpace(_store.GetMeta("start_page_token"));

                    if (forceFullRemoteBootstrap || !hasToken)
                    {
                        UpdateProgress("Building fast Google Drive metadata & MD5 index...", 0, indeterminate: true);
                        var (total, _) = await _api.BootstrapFullIndexAsync(_store, statusReporter, ct).ConfigureAwait(false);
                        Log("INFO", $"Indexed {total:N0} Google Drive items in fast bulk pass.");
                    }
                    else
                    {
                        UpdateProgress("Checking Google Drive delta changes since last sync...", 0, indeterminate: true);
                        var (deltas, _) = await _api.ApplyDeltaChangesAsync(_store, statusReporter, ct).ConfigureAwait(false);
                        Log("INFO", deltas == 0
                            ? "Google Drive remote state unchanged (0 deltas)."
                            : $"Applied {deltas:N0} remote Drive delta change(s).");
                    }
                }

                // Refresh default root display name if needed
                _settings.DefaultRemoteRootName = _store.GetFolderDisplayPath(_settings.DefaultRemoteRootId);

                var enabledMappings = _settings.FolderMappings.Where(m => m.IsEnabled && !string.IsNullOrWhiteSpace(m.LocalPath)).ToList();
                if (enabledMappings.Count == 0)
                {
                    UpdateProgress("No enabled folders configured for Google Drive backup.", 100, indeterminate: false);
                    Log("INFO", "No enabled Google Drive folder mappings.");
                    return;
                }

                var exclusionRules = ParseExclusionSets(_settings);

                // 2. Compare each mapping against indexed remote subtree + 3-way sync_baseline
                for (int mIdx = 0; mIdx < enabledMappings.Count; mIdx++)
                {
                    ct.ThrowIfCancellationRequested();
                    var mapping = enabledMappings[mIdx];
                    if (!Directory.Exists(mapping.LocalPath))
                    {
                        Log("WARN", $"Local folder does not exist, skipping: {mapping.LocalPath}");
                        continue;
                    }

                    string targetFolderId = await ResolveMappingTargetFolderIdAsync(mapping, ct).ConfigureAwait(false);
                    mapping.RemoteDisplayPath = _store.GetFolderDisplayPath(targetFolderId);
                    string mappingKey = BuildMappingKey(mapping.LocalPath, targetFolderId);

                    var (remoteFiles, remoteFolders) = _store.BuildSubtreeIndex(targetFolderId);
                    var baseline = _store.GetBaselineForMapping(mappingKey);

                    UpdateProgress($"Scanning local files in {mapping.DisplayName}...", 0, indeterminate: true);
                    bool followLinks = _settings.FollowSymlinks && mapping.FollowSymlinks;
                    var localFiles = SafeSymlinkEnumerator.EnumerateFiles(
                        mapping.LocalPath,
                        followLinks,
                        (dirName, _) => exclusionRules.ExcludedDirs.Contains(dirName),
                        ct);

                    Log("INFO", $"[{mapping.DisplayName} -> {mapping.RemoteDisplayPath}] {localFiles.Count:N0} local files, {remoteFiles.Count:N0} indexed remote files.");

                    var localSet = new HashSet<string>(localFiles.Select(f => f.RelativePath), StringComparer.OrdinalIgnoreCase);

                    // 2a. Reconcile local files against remote + baseline
                    int totalLocal = localFiles.Count;
                    for (int i = 0; i < totalLocal; i++)
                    {
                        ct.ThrowIfCancellationRequested();
                        var lf = localFiles[i];

                        if (IsFileExcluded(lf.RelativePath, lf.Size, exclusionRules))
                        {
                            _skipped++;
                            continue;
                        }

                        double pct = totalLocal > 0 ? (i + 1) * 100.0 / totalLocal : 100;
                        if (i % 10 == 0 || i == totalLocal - 1)
                            UpdateProgress($"[{mapping.DisplayName}] Checking {i + 1:N0}/{totalLocal:N0}: {lf.RelativePath}", pct, indeterminate: false);

                        if (_isOffline)
                        {
                            Log("INFO", "Sync paused while offline — waiting for network...");
                            UpdateProgress("Paused (offline) — waiting for network...", pct, indeterminate: true);
                            await WaitForOnlineAndReachableAsync(ct).ConfigureAwait(false);
                        }

                        try
                        {
                            remoteFiles.TryGetValue(lf.RelativePath, out var remoteMatch);
                            baseline.TryGetValue(lf.RelativePath, out var baseEntry);
                            await ReconcileLocalFileAsync(lf, mapping.LocalPath, targetFolderId, mappingKey, remoteMatch, baseEntry, remoteFolders, ct).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch (Exception ex) when (IsTransientNetworkException(ex) && !ct.IsCancellationRequested)
                        {
                            Log("WARN", $"Network interrupted while syncing '{lf.RelativePath}'; waiting for connection to retry...");
                            UpdateProgress("Waiting for network connection...", pct, indeterminate: true);
                            await WaitForOnlineAndReachableAsync(ct).ConfigureAwait(false);
                            try
                            {
                                remoteFiles.TryGetValue(lf.RelativePath, out var remoteMatchRetry);
                                baseline.TryGetValue(lf.RelativePath, out var baseEntryRetry);
                                await ReconcileLocalFileAsync(lf, mapping.LocalPath, targetFolderId, mappingKey, remoteMatchRetry, baseEntryRetry, remoteFolders, ct).ConfigureAwait(false);
                            }
                            catch (OperationCanceledException)
                            {
                                throw;
                            }
                            catch (Exception retryEx)
                            {
                                _errors++;
                                Log("ERROR", $"Failed syncing '{lf.RelativePath}': {retryEx.Message}");
                            }
                        }
                        catch (Exception ex)
                        {
                            _errors++;
                            Log("ERROR", $"Failed syncing '{lf.RelativePath}': {ex.Message}");
                        }
                    }

                    // 2b. Reconcile remote-only files (trashes remote files deleted locally, or downloads new/modified remote files in TwoWay mode)
                    bool massDeleteGuardTripped = _settings.DeleteRemoteOnLocalDelete && baseline.Count >= 10 && localFiles.Count == 0;
                    if (massDeleteGuardTripped)
                    {
                        Log("WARN", $"[{mapping.DisplayName}] Local folder appears empty while {baseline.Count:N0} files were previously synced — skipping remote deletions as a safety guard.");
                    }

                    bool allowRemoteDelete = _settings.DeleteRemoteOnLocalDelete && !_api.IsReadOnlyApiKey && !massDeleteGuardTripped;
                    var trashedParentFolderIds = new HashSet<string>(StringComparer.Ordinal);

                    foreach (var kv in remoteFiles)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (localSet.Contains(kv.Key)) continue;
                        if (kv.Value.MimeType.StartsWith("application/vnd.google-apps.", StringComparison.OrdinalIgnoreCase)) continue;
                        if (IsFileExcluded(kv.Key, kv.Value.Size, exclusionRules)) continue;

                        string destLocal = Path.Combine(mapping.LocalPath, kv.Key.Replace('/', '\\'));
                        baseline.TryGetValue(kv.Key, out var baseEntry);

                        try
                        {
                            if (baseEntry != null)
                            {
                                // File was previously synced and is now missing locally
                                if (allowRemoteDelete)
                                {
                                    var liveRemote = await _api.GetSingleFileMetadataAsync(kv.Value.Id, ct).ConfigureAwait(false);
                                    if (liveRemote == null)
                                    {
                                        _store.RemoveRemoteItem(kv.Value.Id);
                                        _store.RemoveBaseline(mappingKey, kv.Key);
                                        continue;
                                    }

                                    bool remoteUnchanged = !string.IsNullOrEmpty(liveRemote.Md5Checksum) &&
                                        string.Equals(liveRemote.Md5Checksum, baseEntry.Md5, StringComparison.OrdinalIgnoreCase);

                                    if (remoteUnchanged)
                                    {
                                        if (await _api.TrashFileAsync(liveRemote.Id, _store, ct).ConfigureAwait(false))
                                        {
                                            _store.RemoveBaseline(mappingKey, kv.Key);
                                            _remoteDeleted++;
                                            if (!string.IsNullOrEmpty(liveRemote.ParentId) &&
                                                liveRemote.ParentId != targetFolderId &&
                                                liveRemote.ParentId != "root")
                                            {
                                                trashedParentFolderIds.Add(liveRemote.ParentId);
                                            }
                                            Log("INFO", $"Trashed on Google Drive (deleted locally): {kv.Key}");
                                        }
                                    }
                                    else if (_settings.Mode == GDriveSyncMode.TwoWay)
                                    {
                                        UpdateProgress($"Restoring {kv.Key}...", 0, indeterminate: true);
                                        await DownloadAndTrackAsync(liveRemote, destLocal, kv.Key, mappingKey, ct).ConfigureAwait(false);
                                        Log("INFO", $"Restored remotely modified file (local copy was deleted): {kv.Key}");
                                    }
                                    else if (_settings.ConflictPolicy == GDriveConflictStrategy.LocalWins)
                                    {
                                        if (await _api.TrashFileAsync(liveRemote.Id, _store, ct).ConfigureAwait(false))
                                        {
                                            _store.RemoveBaseline(mappingKey, kv.Key);
                                            _remoteDeleted++;
                                            if (!string.IsNullOrEmpty(liveRemote.ParentId) &&
                                                liveRemote.ParentId != targetFolderId &&
                                                liveRemote.ParentId != "root")
                                            {
                                                trashedParentFolderIds.Add(liveRemote.ParentId);
                                            }
                                            Log("INFO", $"Trashed on Google Drive (local delete won): {kv.Key}");
                                        }
                                    }
                                    else
                                    {
                                        _conflicts++;
                                        Log("WARN", $"Skipped remote trash (remote copy was modified after local delete): {kv.Key}");
                                    }
                                }
                                else if (_settings.Mode == GDriveSyncMode.TwoWay)
                                {
                                    UpdateProgress($"Downloading {kv.Key}...", 0, indeterminate: true);
                                    await DownloadAndTrackAsync(kv.Value, destLocal, kv.Key, mappingKey, ct).ConfigureAwait(false);
                                }
                            }
                            else if (_settings.Mode == GDriveSyncMode.TwoWay)
                            {
                                // Brand-new remote file not yet in baseline
                                UpdateProgress($"Downloading {kv.Key}...", 0, indeterminate: true);
                                await DownloadAndTrackAsync(kv.Value, destLocal, kv.Key, mappingKey, ct).ConfigureAwait(false);
                            }
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            _errors++;
                            Log("ERROR", $"Remote sync failed for '{kv.Key}': {ex.Message}");
                        }
                    }

                    if (trashedParentFolderIds.Count > 0 && allowRemoteDelete)
                    {
                        await TrashEmptyRemoteParentsAsync(trashedParentFolderIds, targetFolderId, ct).ConfigureAwait(false);
                    }

                    // 2c. Prune stale baseline records where neither local nor remote file exists anymore
                    foreach (var baseKey in baseline.Keys)
                    {
                        if (!localSet.Contains(baseKey) && !remoteFiles.ContainsKey(baseKey))
                        {
                            _store.RemoveBaseline(mappingKey, baseKey);
                        }
                    }
                }

                string deletePart = string.Empty;
                if (_remoteDeleted > 0) deletePart += $", Trashed {_remoteDeleted:N0}";
                if (_localDeleted > 0) deletePart += $", Recycled {_localDeleted:N0}";
                string dlPart = _downloaded > 0 ? $", Downloaded {_downloaded:N0}" : string.Empty;
                string summary = $"Uploaded {_uploaded:N0} ({FormatBytes(_bytesUploaded)}){dlPart}, In-Sync {_upToDate:N0}, Skipped {_skipped:N0}{deletePart}, Conflicts {_conflicts:N0}, Errors {_errors:N0}";
                _settings.LastSyncUtc = DateTime.UtcNow;
                _settings.LastSyncSummary = summary;
                _settings.Save();

                UpdateProgress($"Offsite sync complete: {summary}", 100, indeterminate: false);
                Log("INFO", $"Google Drive sync complete — {summary}");
            }
            catch (OperationCanceledException)
            {
                Log("WARN", "Google Drive sync cancelled.");
                UpdateProgress("Sync cancelled", 0, indeterminate: false);
            }
            catch (DriveRateLimitExhaustedException rlEx)
            {
                _errors++;
                Log("WARN", $"Google Drive sync paused/deferred due to API rate limit ({(int)rlEx.StatusCode} {rlEx.Reason}). Local and remote files remain untouched.");
                UpdateProgress("Paused (Google Drive API rate limit reached — deferred)", 0, indeterminate: false);
            }
            catch (Exception ex)
            {
                _errors++;
                Log("ERROR", $"Google Drive sync failed: {ex.Message}");
                UpdateProgress($"Sync error: {ex.Message}", 0, indeterminate: false);
            }
            finally
            {
                _isSyncing = false;
                _activeSyncCts?.Dispose();
                _activeSyncCts = null;
                _syncGate.Release();
                EmitSnapshot();

                if (_pendingReconnectCatchup && _isRunning && !(_engineCts?.IsCancellationRequested ?? true))
                {
                    _pendingReconnectCatchup = false;
                    var engineToken = _engineCts!.Token;
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await WaitForGoogleReachableAsync(TimeSpan.FromSeconds(45), engineToken).ConfigureAwait(false);
                            await RunReconcileAsync(forceFullRemoteBootstrap: false, triggerReason: "Post-reconnect catch-up sync").ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) { }
                        catch (Exception ex) { Log("WARN", $"Post-reconnect catch-up sync warning: {ex.Message}"); }
                    });
                }
            }
        }

        private async Task ReconcileLocalFileAsync(
            EnumeratedLocalFile lf,
            string mappingLocalRoot,
            string mappingRemoteRootId,
            string mappingKey,
            RemoteDriveItem? remoteMatch,
            SyncBaselineEntry? baseEntry,
            Dictionary<string, string> remoteFolders,
            CancellationToken ct)
        {
            if (!File.Exists(lf.FullPath))
            {
                _skipped++;
                return;
            }

            if (remoteMatch != null)
            {
                // Fast local MD5 check (SQLite-cached by size + mtime)
                string localMd5 = await GoogleDriveApiClient.ComputeLocalMd5Async(
                    lf.FullPath, lf.Size, lf.LastWriteTimeUtc.Ticks, _store, ct).ConfigureAwait(false);

                if (lf.Size == remoteMatch.Size &&
                    !string.IsNullOrEmpty(remoteMatch.Md5Checksum) &&
                    string.Equals(localMd5, remoteMatch.Md5Checksum, StringComparison.OrdinalIgnoreCase))
                {
                    _upToDate++;
                    _store.UpsertBaseline(mappingKey, lf.RelativePath, remoteMatch.Id, localMd5, lf.Size, lf.LastWriteTimeUtc.Ticks, remoteMatch.ModifiedUtcTicks);
                    return;
                }

                // Remote file exists and differs: check live metadata right before uploading
                var liveRemote = await _api.GetSingleFileMetadataAsync(remoteMatch.Id, ct).ConfigureAwait(false);
                if (liveRemote != null)
                {
                    _store.UpsertRemoteItem(liveRemote);

                    if (lf.Size == liveRemote.Size &&
                        !string.IsNullOrEmpty(liveRemote.Md5Checksum) &&
                        string.Equals(localMd5, liveRemote.Md5Checksum, StringComparison.OrdinalIgnoreCase))
                    {
                        _upToDate++;
                        _store.UpsertBaseline(mappingKey, lf.RelativePath, liveRemote.Id, localMd5, lf.Size, lf.LastWriteTimeUtc.Ticks, liveRemote.ModifiedUtcTicks);
                        return;
                    }

                    bool localChanged = baseEntry == null || !string.Equals(localMd5, baseEntry.Md5, StringComparison.OrdinalIgnoreCase);
                    bool remoteChanged = baseEntry == null || !string.Equals(liveRemote.Md5Checksum, baseEntry.Md5, StringComparison.OrdinalIgnoreCase);
                    bool remoteIsNewer = liveRemote.ModifiedUtc > lf.LastWriteTimeUtc.AddSeconds(3);

                    if (_settings.Mode == GDriveSyncMode.TwoWay)
                    {
                        if ((remoteChanged && !localChanged) || (remoteChanged && localChanged && remoteIsNewer))
                        {
                            await DownloadAndTrackAsync(liveRemote, lf.FullPath, lf.RelativePath, mappingKey, ct).ConfigureAwait(false);
                            return;
                        }
                    }
                    else if (remoteIsNewer && _settings.ConflictPolicy == GDriveConflictStrategy.SkipIfRemoteNewer)
                    {
                        _conflicts++;
                        Log("WARN", $"Skipped upload (remote copy is newer): {lf.RelativePath}");
                        return;
                    }

                    // Overwrite remote with local copy
                    string parentIdForUpdate = await EnsureRemoteParentChainAsync(mappingRemoteRootId, lf.RelativePath, remoteFolders, ct).ConfigureAwait(false);
                    await UploadWithProgressAsync(lf, parentIdForUpdate, liveRemote.Id, mappingKey, localMd5, ct).ConfigureAwait(false);
                    return;
                }
                else
                {
                    // Remote copy was deleted/trashed on Drive -> remove stale index record
                    _store.RemoveRemoteItem(remoteMatch.Id);
                }
            }

            // Missing remotely: check if this file was previously synced and deleted on Google Drive
            if (baseEntry != null && _settings.Mode == GDriveSyncMode.TwoWay && _settings.DeleteLocalOnRemoteDelete)
            {
                string localMd5 = await GoogleDriveApiClient.ComputeLocalMd5Async(
                    lf.FullPath, lf.Size, lf.LastWriteTimeUtc.Ticks, _store, ct).ConfigureAwait(false);

                if (string.Equals(localMd5, baseEntry.Md5, StringComparison.OrdinalIgnoreCase))
                {
                    SuppressWatcherForPath(lf.FullPath);
                    if (RecycleBinHelper.MoveToRecycleBin(lf.FullPath))
                    {
                        CleanupEmptyLocalParents(Path.GetDirectoryName(lf.FullPath), mappingLocalRoot);
                        _store.RemoveBaseline(mappingKey, lf.RelativePath);
                        _localDeleted++;
                        Log("INFO", $"Recycled local file (deleted on Google Drive): {lf.RelativePath}");
                        return;
                    }

                    _errors++;
                    Log("WARN", $"Could not move deleted file to Recycle Bin: {lf.RelativePath}");
                    return;
                }

                Log("INFO", $"Re-uploading locally modified file (remote copy was deleted): {lf.RelativePath}");
            }

            // New file not present on remote (or locally modified after remote delete)
            string parentId = await EnsureRemoteParentChainAsync(mappingRemoteRootId, lf.RelativePath, remoteFolders, ct).ConfigureAwait(false);
            await UploadWithProgressAsync(lf, parentId, existingFileId: null, mappingKey, knownLocalMd5: null, ct).ConfigureAwait(false);
        }

        private async Task DownloadAndTrackAsync(
            RemoteDriveItem remote,
            string destLocal,
            string relPath,
            string mappingKey,
            CancellationToken ct)
        {
            SuppressWatcherForPath(destLocal);
            await _api.DownloadFileAsync(remote.Id, destLocal, null, ct).ConfigureAwait(false);

            var fi = new FileInfo(destLocal);
            string md5 = !string.IsNullOrEmpty(remote.Md5Checksum)
                ? remote.Md5Checksum
                : await GoogleDriveApiClient.ComputeLocalMd5Async(destLocal, fi.Length, fi.LastWriteTimeUtc.Ticks, _store, ct).ConfigureAwait(false);

            _store.UpsertLocalMd5(destLocal, fi.Length, fi.LastWriteTimeUtc.Ticks, md5);
            _store.UpsertBaseline(mappingKey, relPath, remote.Id, md5, fi.Length, fi.LastWriteTimeUtc.Ticks, remote.ModifiedUtcTicks);
            _downloaded++;
            Log("INFO", $"Downloaded remote file: {relPath}");
        }

        private async Task UploadWithProgressAsync(
            EnumeratedLocalFile lf,
            string parentFolderId,
            string? existingFileId,
            string mappingKey,
            string? knownLocalMd5,
            CancellationToken ct)
        {
            if (_api.IsReadOnlyApiKey)
            {
                _skipped++;
                return;
            }

            string normalizedPath = Path.GetFullPath(lf.FullPath);
            using var uploadCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _activeUploadCtsByPath[normalizedPath] = uploadCts;

            var progress = new Progress<double>(pct =>
            {
                if (!File.Exists(normalizedPath))
                {
                    try { uploadCts.Cancel(); } catch { }
                    return;
                }
                UpdateProgress($"Uploading {lf.RelativePath} ({pct:F0}%)", pct, indeterminate: false);
            });

            RemoteDriveItem uploaded;
            try
            {
                uploaded = await _api.UploadFileAsync(lf.FullPath, parentFolderId, existingFileId, _store, progress, uploadCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && uploadCts.IsCancellationRequested)
            {
                Log("INFO", $"Aborted upload for '{lf.RelativePath}' because the local file was renamed, moved, or deleted.");
                return;
            }
            catch (FileNotFoundException) when (!ct.IsCancellationRequested)
            {
                Log("INFO", $"Skipped upload for '{lf.RelativePath}' because the local file was renamed, moved, or deleted.");
                return;
            }
            finally
            {
                _activeUploadCtsByPath.TryRemove(new KeyValuePair<string, CancellationTokenSource>(normalizedPath, uploadCts));
            }

            // If the file was renamed, moved, or deleted right as a new upload finished, clean up the orphaned remote file
            if (!File.Exists(normalizedPath))
            {
                if (existingFileId == null && !string.IsNullOrWhiteSpace(uploaded.Id))
                {
                    try
                    {
                        await _api.TrashFileAsync(uploaded.Id, _store, ct).ConfigureAwait(false);
                    }
                    catch { }
                }
                Log("INFO", $"Cleaned up upload for '{lf.RelativePath}' because the local file was renamed, moved, or deleted during upload.");
                return;
            }

            string effectiveMd5 = !string.IsNullOrEmpty(uploaded.Md5Checksum)
                ? uploaded.Md5Checksum
                : (knownLocalMd5 ?? await GoogleDriveApiClient.ComputeLocalMd5Async(lf.FullPath, lf.Size, lf.LastWriteTimeUtc.Ticks, _store, ct).ConfigureAwait(false));

            if (!string.IsNullOrEmpty(effectiveMd5))
            {
                _store.UpsertLocalMd5(lf.FullPath, lf.Size, lf.LastWriteTimeUtc.Ticks, effectiveMd5);
            }
            _store.UpsertBaseline(mappingKey, lf.RelativePath, uploaded.Id, effectiveMd5, lf.Size, lf.LastWriteTimeUtc.Ticks, uploaded.ModifiedUtcTicks);
            _uploaded++;
            _bytesUploaded += lf.Size;
            Log("INFO", $"{(existingFileId == null ? "Uploaded" : "Updated")}: {lf.RelativePath} ({FormatBytes(lf.Size)})");
        }

        private async Task TrashEmptyRemoteParentsAsync(HashSet<string> candidateFolderIds, string mappingRootFolderId, CancellationToken ct)
        {
            var queue = new Queue<string>(candidateFolderIds);
            var visited = new HashSet<string>(StringComparer.Ordinal);

            while (queue.Count > 0)
            {
                string folderId = queue.Dequeue();
                if (string.IsNullOrWhiteSpace(folderId) ||
                    folderId == mappingRootFolderId ||
                    folderId == "root" ||
                    !visited.Add(folderId))
                    continue;

                try
                {
                    if (!await _api.IsFolderEmptyLiveAsync(folderId, ct).ConfigureAwait(false))
                        continue;

                    var info = _store.GetRemoteItemById(folderId);
                    string? parentId = info?.ParentId;
                    await _api.TrashFileAsync(folderId, _store, ct).ConfigureAwait(false);
                    if (!string.IsNullOrEmpty(parentId) && parentId != mappingRootFolderId && parentId != "root")
                    {
                        queue.Enqueue(parentId);
                    }
                }
                catch { }
            }
        }

        private async Task<string> ResolveMappingTargetFolderIdAsync(GDriveFolderMapping mapping, CancellationToken ct)
        {
            string baseParentId = mapping.GetEffectiveRemoteParentId(_settings.DefaultRemoteRootId);
            if (mapping.SyncDirectlyIntoParent)
                return baseParentId;

            string targetName = string.IsNullOrWhiteSpace(mapping.RemoteTargetFolderName)
                ? mapping.DisplayName
                : mapping.RemoteTargetFolderName;

            if (string.IsNullOrWhiteSpace(targetName))
                return baseParentId;

            return await _api.GetOrCreateFolderAsync(targetName, baseParentId, _store, ct).ConfigureAwait(false);
        }

        private async Task<string> EnsureRemoteParentChainAsync(
            string mappingRootFolderId,
            string relPath,
            Dictionary<string, string> folderCache,
            CancellationToken ct)
        {
            string[] parts = relPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length <= 1)
                return mappingRootFolderId;

            string currentId = mappingRootFolderId;
            string currentRel = string.Empty;

            for (int i = 0; i < parts.Length - 1; i++)
            {
                string seg = parts[i];
                currentRel = string.IsNullOrEmpty(currentRel) ? seg : $"{currentRel}/{seg}";

                if (folderCache.TryGetValue(currentRel, out string? existingId))
                {
                    currentId = existingId;
                    continue;
                }

                currentId = await _api.GetOrCreateFolderAsync(seg, currentId, _store, ct).ConfigureAwait(false);
                folderCache[currentRel] = currentId;
            }

            return currentId;
        }

        private void SetupWatchers()
        {
            TeardownWatchers();
            if (!_settings.EnableRealtimeWatcher || _isWatcherPaused) return;

            var exclusionRules = ParseExclusionSets(_settings);
            foreach (var mapping in _settings.FolderMappings.Where(m => m.IsEnabled && Directory.Exists(m.LocalPath)))
            {
                var targets = SafeSymlinkEnumerator.DiscoverWatchTargets(
                    mapping,
                    (dirName, _) => exclusionRules.ExcludedDirs.Contains(dirName));

                foreach (var target in targets)
                {
                    try
                    {
                        var watcher = new FileSystemWatcher(target.RealDirectoryPath)
                        {
                            IncludeSubdirectories = true,
                            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.CreationTime
                        };

                        watcher.Created += (_, e) => EnqueueWatchUpsert(target, e.FullPath);
                        watcher.Changed += (_, e) => EnqueueWatchUpsert(target, e.FullPath);
                        watcher.Deleted += (_, e) => EnqueueWatchDelete(target, e.FullPath);
                        watcher.Renamed += (_, e) => EnqueueWatchRename(target, e.OldFullPath, e.FullPath);
                        watcher.EnableRaisingEvents = true;

                        _watchers.Add((watcher, target));
                    }
                    catch (Exception ex)
                    {
                        Log("WARN", $"Could not watch '{target.RealDirectoryPath}': {ex.Message}");
                    }
                }
            }

            if (_watchers.Count > 0)
            {
                Log("INFO", $"Real-time watcher active across {_watchers.Count} directory/junction root(s).");
            }
        }

        private void TeardownWatchers()
        {
            foreach (var (w, _) in _watchers)
            {
                try
                {
                    w.EnableRaisingEvents = false;
                    w.Dispose();
                }
                catch { }
            }
            _watchers.Clear();
        }

        private static string BuildMappingKey(string localPath, string remoteRootId) =>
            $"{localPath.Trim().TrimEnd('\\').ToLowerInvariant()}|{remoteRootId}";

        private void SuppressWatcherForPath(string fullPath, int seconds = 5)
        {
            _suppressWatcherUntilUtc[fullPath] = DateTime.UtcNow.AddSeconds(seconds);
        }

        private bool IsWatcherSuppressed(string fullPath)
        {
            if (_suppressWatcherUntilUtc.TryGetValue(fullPath, out var until))
            {
                if (DateTime.UtcNow <= until)
                    return true;
                _suppressWatcherUntilUtc.TryRemove(fullPath, out _);
            }
            return false;
        }

        private void EnqueueWatchUpsert(SymlinkWatchTarget target, string fullPath)
        {
            if (!_isRunning || _isWatcherPaused || !_settings.EnableRealtimeWatcher) return;
            if (IsWatcherSuppressed(fullPath)) return;
            if (Directory.Exists(fullPath)) return;

            string rel = target.TranslateToLogicalRelativePath(fullPath);
            if (string.IsNullOrWhiteSpace(rel)) return;

            string key = $"{target.Mapping.LocalPath}|{rel}";
            _pendingWatchEvents[key] = new PendingWatchItem(WatchAction.Upsert, target.Mapping, fullPath, rel, null, DateTime.UtcNow.AddMilliseconds(2500));
        }

        private void CancelActiveUploadsForPath(string fullPath)
        {
            if (string.IsNullOrWhiteSpace(fullPath) || _activeUploadCtsByPath.IsEmpty) return;

            string normalized;
            try { normalized = Path.GetFullPath(fullPath); }
            catch { normalized = fullPath; }

            string folderPrefix = normalized.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;

            foreach (var kv in _activeUploadCtsByPath)
            {
                if (string.Equals(kv.Key, normalized, StringComparison.OrdinalIgnoreCase) ||
                    kv.Key.StartsWith(folderPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    try { kv.Value.Cancel(); } catch { }
                }
            }
        }

        private void EnqueueWatchDelete(SymlinkWatchTarget target, string fullPath)
        {
            if (!_isRunning || _isWatcherPaused || !_settings.EnableRealtimeWatcher) return;
            if (IsWatcherSuppressed(fullPath)) return;

            CancelActiveUploadsForPath(fullPath);

            string rel = target.TranslateToLogicalRelativePath(fullPath);
            if (string.IsNullOrWhiteSpace(rel)) return;

            string key = $"{target.Mapping.LocalPath}|{rel}";
            _pendingWatchEvents[key] = new PendingWatchItem(WatchAction.Delete, target.Mapping, fullPath, rel, null, DateTime.UtcNow.AddMilliseconds(2500));
        }

        private void EnqueueWatchRename(SymlinkWatchTarget target, string oldFullPath, string newFullPath)
        {
            if (!_isRunning || _isWatcherPaused || !_settings.EnableRealtimeWatcher) return;
            if (IsWatcherSuppressed(newFullPath) || IsWatcherSuppressed(oldFullPath)) return;

            CancelActiveUploadsForPath(oldFullPath);

            string oldRel = target.TranslateToLogicalRelativePath(oldFullPath);
            string newRel = target.TranslateToLogicalRelativePath(newFullPath);
            if (string.IsNullOrWhiteSpace(newRel)) return;

            if (string.IsNullOrWhiteSpace(oldRel))
            {
                EnqueueWatchUpsert(target, newFullPath);
                return;
            }

            // Clear any queued delete on oldRel if it was actually moved/renamed
            _pendingWatchEvents.TryRemove($"{target.Mapping.LocalPath}|{oldRel}", out _);

            string key = $"{target.Mapping.LocalPath}|{newRel}";
            _pendingWatchEvents[key] = new PendingWatchItem(WatchAction.Rename, target.Mapping, newFullPath, newRel, oldRel, DateTime.UtcNow.AddMilliseconds(2500));
        }

        private void StartDebounceWorker(CancellationToken ct)
        {
            _debounceWorkerTask = Task.Run(async () =>
            {
                while (!ct.IsCancellationRequested)
                {
                    try
                    {
                        await Task.Delay(750, ct).ConfigureAwait(false);
                        if (_isOffline || !_api.IsConnected || _pendingWatchEvents.IsEmpty) continue;

                        DateTime now = DateTime.UtcNow;
                        var ready = _pendingWatchEvents.Where(kv => kv.Value.DueUtc <= now).Select(kv => kv.Key).ToList();
                        if (ready.Count == 0) continue;

                        if (!await _syncGate.WaitAsync(100, ct).ConfigureAwait(false))
                            continue;

                        try
                        {
                            var rules = ParseExclusionSets(_settings);
                            foreach (var k in ready)
                            {
                                if (ct.IsCancellationRequested || _isOffline) break;
                                if (!_pendingWatchEvents.TryRemove(k, out var item)) continue;

                                try
                                {
                                    string targetFolderId = await ResolveMappingTargetFolderIdAsync(item.Mapping, ct).ConfigureAwait(false);
                                    string mappingKey = BuildMappingKey(item.Mapping.LocalPath, targetFolderId);
                                    var (remoteFiles, remoteFolders) = _store.BuildSubtreeIndex(targetFolderId);

                                    if (item.Action == WatchAction.Delete)
                                    {
                                        if (File.Exists(item.FullPath) || Directory.Exists(item.FullPath))
                                            continue;
                                        if (!_settings.DeleteRemoteOnLocalDelete || _api.IsReadOnlyApiKey)
                                            continue;

                                        if (remoteFiles.TryGetValue(item.RelPath, out var rf))
                                        {
                                            if (!IsFileExcluded(item.RelPath, 0, rules) &&
                                                await _api.TrashFileAsync(rf.Id, _store, ct).ConfigureAwait(false))
                                            {
                                                _store.RemoveBaseline(mappingKey, item.RelPath);
                                                _remoteDeleted++;
                                                Log("INFO", $"Trashed on Google Drive (deleted locally): {item.RelPath}");
                                                if (!string.IsNullOrEmpty(rf.ParentId) && rf.ParentId != targetFolderId && rf.ParentId != "root")
                                                {
                                                    await TrashEmptyRemoteParentsAsync([rf.ParentId], targetFolderId, ct).ConfigureAwait(false);
                                                }
                                            }
                                        }
                                        else if (remoteFolders.TryGetValue(item.RelPath, out var remoteFolderId))
                                        {
                                            if (await _api.TrashFileAsync(remoteFolderId, _store, ct).ConfigureAwait(false))
                                            {
                                                var childBaselines = _store.GetBaselineEntriesByPrefix(mappingKey, item.RelPath);
                                                foreach (var cb in childBaselines)
                                                    _store.RemoveBaseline(mappingKey, cb.RelPath);
                                                _remoteDeleted++;
                                                Log("INFO", $"Trashed folder on Google Drive (deleted locally): {item.RelPath}");
                                            }
                                        }
                                        else
                                        {
                                            var childBaselines = _store.GetBaselineEntriesByPrefix(mappingKey, item.RelPath);
                                            foreach (var cb in childBaselines)
                                            {
                                                if (remoteFiles.TryGetValue(cb.RelPath, out var childRemote) &&
                                                    await _api.TrashFileAsync(childRemote.Id, _store, ct).ConfigureAwait(false))
                                                {
                                                    _remoteDeleted++;
                                                }
                                                _store.RemoveBaseline(mappingKey, cb.RelPath);
                                            }
                                        }
                                        continue;
                                    }

                                    if (item.Action == WatchAction.Rename)
                                    {
                                        if (Directory.Exists(item.FullPath))
                                        {
                                            if (!string.IsNullOrEmpty(item.OldRelPath) &&
                                                !_api.IsReadOnlyApiKey &&
                                                remoteFolders.TryGetValue(item.OldRelPath, out var oldFolderId))
                                            {
                                                string oldParentRel = Path.GetDirectoryName(item.OldRelPath.Replace('/', '\\'))?.Replace('\\', '/') ?? string.Empty;
                                                string newParentRel = Path.GetDirectoryName(item.RelPath.Replace('/', '\\'))?.Replace('\\', '/') ?? string.Empty;
                                                string? oldParentId = string.IsNullOrEmpty(oldParentRel) ? targetFolderId : (remoteFolders.TryGetValue(oldParentRel, out var opid) ? opid : null);
                                                string newParentId = await EnsureRemoteParentChainAsync(targetFolderId, item.RelPath, remoteFolders, ct).ConfigureAwait(false);

                                                await _api.RenameOrMoveFileAsync(
                                                    oldFolderId,
                                                    Path.GetFileName(item.FullPath),
                                                    string.Equals(oldParentRel, newParentRel, StringComparison.OrdinalIgnoreCase) ? null : oldParentId,
                                                    string.Equals(oldParentRel, newParentRel, StringComparison.OrdinalIgnoreCase) ? null : newParentId,
                                                    _store,
                                                    ct).ConfigureAwait(false);

                                                var oldEntries = _store.GetBaselineEntriesByPrefix(mappingKey, item.OldRelPath);
                                                foreach (var entry in oldEntries)
                                                {
                                                    string suffix = entry.RelPath.Length > item.OldRelPath.Length
                                                        ? entry.RelPath[item.OldRelPath.Length..]
                                                        : string.Empty;
                                                    _store.RenameBaseline(mappingKey, entry.RelPath, item.RelPath + suffix);
                                                }

                                                Log("INFO", $"Renamed folder on Google Drive: {item.OldRelPath} -> {item.RelPath}");
                                            }
                                            continue;
                                        }

                                        if (!File.Exists(item.FullPath)) continue;
                                        var rfi = new FileInfo(item.FullPath);
                                        if (IsFileExcluded(item.RelPath, rfi.Length, rules))
                                        {
                                            if (_settings.DeleteRemoteOnLocalDelete &&
                                                !_api.IsReadOnlyApiKey &&
                                                !string.IsNullOrEmpty(item.OldRelPath) &&
                                                remoteFiles.TryGetValue(item.OldRelPath, out var oldRemoteExcl))
                                            {
                                                if (await _api.TrashFileAsync(oldRemoteExcl.Id, _store, ct).ConfigureAwait(false))
                                                {
                                                    _store.RemoveBaseline(mappingKey, item.OldRelPath);
                                                    _remoteDeleted++;
                                                    Log("INFO", $"Trashed on Google Drive (renamed to excluded name): {item.OldRelPath}");
                                                }
                                            }
                                            continue;
                                        }

                                        if (!string.IsNullOrEmpty(item.OldRelPath) &&
                                            !_api.IsReadOnlyApiKey &&
                                            remoteFiles.TryGetValue(item.OldRelPath, out var oldRemote))
                                        {
                                            string newParentId = await EnsureRemoteParentChainAsync(targetFolderId, item.RelPath, remoteFolders, ct).ConfigureAwait(false);
                                            var renamedRemote = await _api.RenameOrMoveFileAsync(
                                                oldRemote.Id,
                                                Path.GetFileName(item.FullPath),
                                                oldRemote.ParentId,
                                                newParentId,
                                                _store,
                                                ct).ConfigureAwait(false);

                                            _store.RenameBaseline(mappingKey, item.OldRelPath, item.RelPath, renamedRemote.Id);
                                            Log("INFO", $"Renamed on Google Drive: {item.OldRelPath} -> {item.RelPath}");

                                            var baseAfterRename = _store.GetBaselineEntry(mappingKey, item.RelPath);
                                            var rlf = new EnumeratedLocalFile
                                            {
                                                FullPath = item.FullPath,
                                                RelativePath = item.RelPath,
                                                Size = rfi.Length,
                                                LastWriteTimeUtc = rfi.LastWriteTimeUtc
                                            };
                                            await ReconcileLocalFileAsync(rlf, item.Mapping.LocalPath, targetFolderId, mappingKey, renamedRemote, baseAfterRename, remoteFolders, ct).ConfigureAwait(false);
                                            continue;
                                        }
                                    }

                                    // WatchAction.Upsert (or Rename where old file was not on Drive)
                                    if (!File.Exists(item.FullPath)) continue;
                                    var fi = new FileInfo(item.FullPath);
                                    if (IsFileExcluded(item.RelPath, fi.Length, rules)) continue;

                                    remoteFiles.TryGetValue(item.RelPath, out var remoteMatch);
                                    var baseEntry = _store.GetBaselineEntry(mappingKey, item.RelPath);

                                    var lf = new EnumeratedLocalFile
                                    {
                                        FullPath = item.FullPath,
                                        RelativePath = item.RelPath,
                                        Size = fi.Length,
                                        LastWriteTimeUtc = fi.LastWriteTimeUtc
                                    };

                                    await ReconcileLocalFileAsync(lf, item.Mapping.LocalPath, targetFolderId, mappingKey, remoteMatch, baseEntry, remoteFolders, ct).ConfigureAwait(false);
                                }
                                catch (OperationCanceledException)
                                {
                                    throw;
                                }
                                catch (DriveRateLimitExhaustedException rlEx)
                                {
                                    int deferSec = Math.Max(65, (int)Math.Ceiling(rlEx.RetryAfter?.TotalSeconds ?? 65));
                                    _pendingWatchEvents[k] = item with { DueUtc = DateTime.UtcNow.AddSeconds(deferSec) };
                                    Log("WARN", $"Real-time sync deferred {deferSec}s due to Google Drive API rate limit ({(int)rlEx.StatusCode} {rlEx.Reason}).");
                                    break;
                                }
                                catch (Exception ex) when (IsTransientNetworkException(ex))
                                {
                                    _pendingWatchEvents[k] = item with { DueUtc = DateTime.UtcNow.AddSeconds(10) };
                                    Log("WARN", $"Real-time sync queue warning (retrying in 10s): {ex.Message}");
                                    break;
                                }
                            }
                            EmitSnapshot();
                        }
                        finally
                        {
                            _syncGate.Release();
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch (DriveRateLimitExhaustedException rlEx)
                    {
                        Log("WARN", $"Real-time sync queue deferred due to Google Drive API rate limit ({(int)rlEx.StatusCode} {rlEx.Reason}).");
                    }
                    catch (Exception ex)
                    {
                        Log("WARN", $"Real-time sync queue warning: {ex.Message}");
                    }
                }
            }, ct);
        }

        private void StartRemotePollWorker(CancellationToken ct)
        {
            _remotePollWorkerTask = Task.Run(async () =>
            {
                DateTime lastPollUtc = DateTime.UtcNow;
                while (!ct.IsCancellationRequested)
                {
                    try
                    {
                        await Task.Delay(15000, ct).ConfigureAwait(false);
                        int intervalMin = _settings.RemotePollIntervalMinutes;
                        if (intervalMin <= 0 || _isOffline || !_api.IsConnected || _isWatcherPaused || _isSyncing)
                            continue;

                        if (DateTime.UtcNow - lastPollUtc < TimeSpan.FromMinutes(intervalMin))
                            continue;

                        if (!await _syncGate.WaitAsync(0, ct).ConfigureAwait(false))
                            continue;

                        int deltas = 0;
                        try
                        {
                            lastPollUtc = DateTime.UtcNow;
                            (deltas, _) = await _api.ApplyDeltaChangesAsync(_store, status: null, ct).ConfigureAwait(false);
                        }
                        finally
                        {
                            _syncGate.Release();
                        }

                        if (deltas > 0)
                        {
                            Log("INFO", $"Detected {deltas:N0} remote Google Drive change(s) — syncing updates...");
                            await RunReconcileAsync(forceFullRemoteBootstrap: false, triggerReason: "Remote Drive change detected", skipRemoteDeltaFetch: true).ConfigureAwait(false);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch (DriveRateLimitExhaustedException rlEx)
                    {
                        Log("WARN", $"Remote Drive change poll deferred due to API rate limit ({(int)rlEx.StatusCode} {rlEx.Reason}).");
                        lastPollUtc = DateTime.UtcNow;
                    }
                    catch (Exception ex)
                    {
                        Log("WARN", $"Remote Drive change poll warning: {ex.Message}");
                    }
                }
            }, ct);
        }

        private void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e)
        {
            if (!e.IsAvailable)
            {
                if (!_isOffline)
                {
                    _isOffline = true;
                    _offlineSinceUtc = DateTime.UtcNow;
                    _onlineEvent.Reset();
                    Log("WARN", "Network connection lost — pausing Google Drive uploads until online.");
                    EmitSnapshot();
                }
                return;
            }

            if (_isOffline)
            {
                TimeSpan outage = _offlineSinceUtc.HasValue ? DateTime.UtcNow - _offlineSinceUtc.Value : TimeSpan.Zero;
                _isOffline = false;
                _offlineSinceUtc = null;
                _onlineEvent.Set();

                if (outage >= ReconnectRescanThreshold)
                {
                    if (_isSyncing)
                    {
                        _pendingReconnectCatchup = true;
                        Log("INFO", $"Network restored after {outage.TotalMinutes:F1} min outage (>=5 min) — active sync will resume and run a follow-up catch-up pass when finished.");
                        EmitSnapshot();
                    }
                    else
                    {
                        Log("INFO", $"Network restored after {outage.TotalMinutes:F1} min outage (>=5 min) — waiting for network readiness, then running delta catch-up sync.");
                        var engineToken = _engineCts?.Token ?? CancellationToken.None;
                        _ = Task.Run(async () =>
                        {
                            try
                            {
                                await Task.Delay(4000, engineToken).ConfigureAwait(false);
                                await WaitForGoogleReachableAsync(TimeSpan.FromSeconds(45), engineToken).ConfigureAwait(false);
                                await RunReconcileAsync(forceFullRemoteBootstrap: false, triggerReason: "Reconnect after >5 min outage").ConfigureAwait(false);
                            }
                            catch (OperationCanceledException) { }
                            catch (Exception ex) { Log("WARN", $"Reconnect catch-up trigger warning: {ex.Message}"); }
                        });
                    }
                }
                else
                {
                    Log("INFO", $"Network restored after {outage.TotalSeconds:F0}s — resuming queued uploads without rescanning Drive.");
                    EmitSnapshot();
                }
            }
        }

        private async Task WaitForOnlineAndReachableAsync(CancellationToken ct)
        {
            while (_isOffline)
            {
                ct.ThrowIfCancellationRequested();
                await Task.Delay(1000, ct).ConfigureAwait(false);
            }
            await WaitForGoogleReachableAsync(TimeSpan.FromSeconds(45), ct).ConfigureAwait(false);
        }

        private static async Task WaitForGoogleReachableAsync(TimeSpan maxWait, CancellationToken ct)
        {
            var deadline = DateTime.UtcNow + maxWait;
            while (DateTime.UtcNow < deadline)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    using var tcp = new TcpClient();
                    using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    connectCts.CancelAfter(TimeSpan.FromSeconds(3));
                    await tcp.ConnectAsync("www.googleapis.com", 443, connectCts.Token).ConfigureAwait(false);
                    return;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                    await Task.Delay(2000, ct).ConfigureAwait(false);
                }
            }
        }

        private static bool IsTransientNetworkException(Exception ex)
        {
            for (Exception? cur = ex; cur != null; cur = cur.InnerException)
            {
                if (cur is HttpRequestException or SocketException)
                    return true;
                if (cur.Message.Contains("unreachable network", StringComparison.OrdinalIgnoreCase) ||
                    cur.Message.Contains("No such host", StringComparison.OrdinalIgnoreCase) ||
                    cur.Message.Contains("actively refused", StringComparison.OrdinalIgnoreCase) ||
                    cur.Message.Contains("connection was aborted", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        private static bool HasAnyCredentials(GDriveSettings s) =>
            (!string.IsNullOrWhiteSpace(s.ClientId) && !string.IsNullOrWhiteSpace(s.ClientSecret))
            || (!string.IsNullOrWhiteSpace(s.CredentialsJsonPath) && File.Exists(s.CredentialsJsonPath))
            || !string.IsNullOrWhiteSpace(s.ApiKey);

        private sealed class ExclusionRules
        {
            public HashSet<string> ExcludedDirs { get; init; } = new(StringComparer.OrdinalIgnoreCase);
            public HashSet<string> ExcludedExts { get; init; } = new(StringComparer.OrdinalIgnoreCase);
            public long MaxBytes { get; init; }
        }

        private static ExclusionRules ParseExclusionSets(GDriveSettings settings)
        {
            var dirs = settings.ExcludeFolderNames
                .Split([',', ';'], StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.Trim())
                .Where(s => s.Length > 0);

            var exts = settings.ExcludeExtensions
                .Split([',', ';'], StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.Trim().TrimStart('*'))
                .Select(s => s.StartsWith('.') ? s : "." + s)
                .Where(s => s.Length > 1);

            return new ExclusionRules
            {
                ExcludedDirs = new HashSet<string>(dirs, StringComparer.OrdinalIgnoreCase),
                ExcludedExts = new HashSet<string>(exts, StringComparer.OrdinalIgnoreCase),
                MaxBytes = settings.MaxFileSizeMb > 0 ? settings.MaxFileSizeMb * 1024L * 1024L : 0
            };
        }

        private static bool IsFileExcluded(string relPath, long fileSize, ExclusionRules rules)
        {
            if (rules.MaxBytes > 0 && fileSize > rules.MaxBytes)
                return true;

            string[] segments = relPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < segments.Length - 1; i++)
            {
                if (rules.ExcludedDirs.Contains(segments[i]))
                    return true;
            }

            string fileName = segments.Length > 0 ? segments[^1] : relPath;
            if (fileName.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase) ||
                fileName.Equals("thumbs.db", StringComparison.OrdinalIgnoreCase) ||
                fileName.Equals("parent.lock", StringComparison.OrdinalIgnoreCase) ||
                ConflictArtifactRegex.IsMatch(fileName))
                return true;

            string ext = Path.GetExtension(fileName);
            return !string.IsNullOrEmpty(ext) && rules.ExcludedExts.Contains(ext);
        }

        private void ResetRunCounters()
        {
            _uploaded = 0;
            _downloaded = 0;
            _remoteDeleted = 0;
            _localDeleted = 0;
            _upToDate = 0;
            _skipped = 0;
            _conflicts = 0;
            _errors = 0;
            _bytesUploaded = 0;
        }

        private void UpdateProgress(string detail, double pct, bool indeterminate)
        {
            _statusDetail = detail;
            _progressPct = Math.Clamp(pct, 0, 100);
            _isIndeterminate = indeterminate;
            EmitSnapshot();
        }

        public GDriveEngineSnapshot GetSnapshot()
        {
            string stateLabel = _isOffline ? "Offline"
                : _isSyncing ? "Syncing..."
                : !_api.IsConnected ? "Not Connected"
                : IsWatcherActive && _settings.RemotePollIntervalMinutes > 0 ? "Mirror • Watching"
                : IsWatcherActive ? "Watching • Scan-Once"
                : "Connected • Idle";

            return new GDriveEngineSnapshot
            {
                IsConnected = _api.IsConnected,
                IsSyncing = _isSyncing,
                IsWatching = IsWatcherActive,
                IsOffline = _isOffline,
                StateLabel = stateLabel,
                StatusDetail = _statusDetail,
                AccountEmail = _accountEmail,
                AccountDisplayName = _accountDisplayName,
                QuotaUsedBytes = _quotaUsed,
                QuotaTotalBytes = _quotaTotal,
                IndexedRemoteCount = _store.GetRemoteItemCount(),
                UploadedCount = _uploaded,
                DownloadedCount = _downloaded,
                RemoteDeletedCount = _remoteDeleted,
                LocalDeletedCount = _localDeleted,
                UpToDateCount = _upToDate,
                SkippedCount = _skipped,
                ConflictSkippedCount = _conflicts,
                ErrorCount = _errors,
                BytesUploaded = _bytesUploaded,
                ProgressPercent = _progressPct,
                IsIndeterminate = _isIndeterminate,
                LastSyncUtc = _settings.LastSyncUtc,
                LastSyncSummary = _settings.LastSyncSummary,
                ApiQuota = _api.QuotaTracker.GetSnapshot()
            };
        }

        private static void CleanupEmptyLocalParents(string? dir, string stopRoot)
        {
            try
            {
                string normStop = stopRoot.TrimEnd('\\');
                while (!string.IsNullOrEmpty(dir))
                {
                    if (string.Equals(dir.TrimEnd('\\'), normStop, StringComparison.OrdinalIgnoreCase))
                        break;
                    if (!Directory.Exists(dir)) break;
                    if (Directory.EnumerateFileSystemEntries(dir).Any()) break;
                    Directory.Delete(dir, false);
                    dir = Path.GetDirectoryName(dir);
                }
            }
            catch { }
        }

        private static class RecycleBinHelper
        {
            private const uint FO_DELETE = 0x0003;
            private const ushort FOF_SILENT = 0x0004;
            private const ushort FOF_NOCONFIRMATION = 0x0010;
            private const ushort FOF_ALLOWUNDO = 0x0040;
            private const ushort FOF_NOERRORUI = 0x0400;

            [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
            private struct SHFILEOPSTRUCTW
            {
                public IntPtr hwnd;
                public uint wFunc;
                [MarshalAs(UnmanagedType.LPWStr)]
                public string pFrom;
                [MarshalAs(UnmanagedType.LPWStr)]
                public string? pTo;
                public ushort fFlags;
                [MarshalAs(UnmanagedType.Bool)]
                public bool fAnyOperationsAborted;
                public IntPtr hNameMappings;
                [MarshalAs(UnmanagedType.LPWStr)]
                public string? lpszProgressTitle;
            }

            [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
            private static extern int SHFileOperationW(ref SHFILEOPSTRUCTW FileOp);

            public static bool MoveToRecycleBin(string path)
            {
                string clean = path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path[4..] : path;
                if (!File.Exists(clean) && !Directory.Exists(clean))
                    return true;

                var op = new SHFILEOPSTRUCTW
                {
                    wFunc = FO_DELETE,
                    pFrom = clean + "\0\0",
                    fFlags = FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_SILENT | FOF_NOERRORUI
                };

                int res = SHFileOperationW(ref op);
                return res == 0 && !op.fAnyOperationsAborted && !File.Exists(clean) && !Directory.Exists(clean);
            }
        }

        private void EmitSnapshot() => OnStatusChanged?.Invoke(GetSnapshot());

        private void Log(string level, string msg)
        {
            AppLogger.Write(level, "GDRIVE", msg);
            OnLog?.Invoke(level, msg);
        }

        public static string FormatBytes(long bytes)
        {
            if (bytes < 1024) return $"{bytes} B";
            double kb = bytes / 1024.0;
            if (kb < 1024) return $"{kb:F1} KB";
            double mb = kb / 1024.0;
            if (mb < 1024) return $"{mb:F2} MB";
            double gb = mb / 1024.0;
            if (gb < 1024) return $"{gb:F2} GB";
            return $"{gb / 1024.0:F2} TB";
        }

        public void Dispose()
        {
            StopEngine();
            _onlineEvent.Dispose();
            _api.Dispose();
            _store.Dispose();
            _syncGate.Dispose();
        }
    }
}
