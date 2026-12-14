using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace xBackup.GDrive
{
    public enum GDriveSyncMode
    {
        UploadOnly,
        TwoWay
    }

    public enum GDriveConflictStrategy
    {
        SkipIfRemoteNewer,
        LocalWins,
        KeepNewer
    }

    public class GDriveFolderMapping : INotifyPropertyChanged
    {
        private string _localPath = string.Empty;
        private string _displayName = string.Empty;
        private string _remoteParentFolderId = "root";
        private string _remoteTargetFolderName = string.Empty;
        private bool _syncDirectlyIntoParent = false;
        private string _remoteDisplayPath = "My Drive";
        private bool _followSymlinks = true;
        private bool _isEnabled = true;

        public string LocalPath
        {
            get => _localPath;
            set
            {
                if (SetField(ref _localPath, value))
                {
                    if (string.IsNullOrWhiteSpace(_displayName) && !string.IsNullOrWhiteSpace(value))
                    {
                        DisplayName = Path.GetFileName(value.TrimEnd('\\', '/'));
                    }
                    if (string.IsNullOrWhiteSpace(_remoteTargetFolderName) && !string.IsNullOrWhiteSpace(value))
                    {
                        RemoteTargetFolderName = Path.GetFileName(value.TrimEnd('\\', '/'));
                    }
                }
            }
        }

        public string DisplayName
        {
            get => _displayName;
            set => SetField(ref _displayName, value);
        }

        /// <summary>
        /// Empty = use DefaultRemoteRootId from GDriveSettings; "root" = My Drive root; or an explicit Drive Folder ID.
        /// </summary>
        public string RemoteParentFolderId
        {
            get => _remoteParentFolderId;
            set => SetField(ref _remoteParentFolderId, NormalizeDriveId(value, allowEmpty: true));
        }

        /// <summary>
        /// Name of the folder created/matched inside RemoteParentFolderId (unless SyncDirectlyIntoParent is true).
        /// </summary>
        public string RemoteTargetFolderName
        {
            get => _remoteTargetFolderName;
            set => SetField(ref _remoteTargetFolderName, value?.Trim() ?? string.Empty);
        }

        /// <summary>
        /// When true, files inside LocalPath go directly into RemoteParentFolderId without creating a subfolder.
        /// </summary>
        public bool SyncDirectlyIntoParent
        {
            get => _syncDirectlyIntoParent;
            set => SetField(ref _syncDirectlyIntoParent, value);
        }

        public string RemoteDisplayPath
        {
            get => _remoteDisplayPath;
            set => SetField(ref _remoteDisplayPath, value);
        }

        public bool FollowSymlinks
        {
            get => _followSymlinks;
            set => SetField(ref _followSymlinks, value);
        }

        public bool IsEnabled
        {
            get => _isEnabled;
            set => SetField(ref _isEnabled, value);
        }

        [JsonIgnore]
        public string EffectiveSummary => string.IsNullOrWhiteSpace(RemoteDisplayPath)
            ? (SyncDirectlyIntoParent ? RemoteParentFolderId : $"{RemoteParentFolderId} > {RemoteTargetFolderName}")
            : RemoteDisplayPath;

        public string GetEffectiveRemoteParentId(string defaultRootId)
        {
            if (!string.IsNullOrWhiteSpace(RemoteParentFolderId))
                return RemoteParentFolderId;
            return string.IsNullOrWhiteSpace(defaultRootId) ? "root" : defaultRootId;
        }

        public static string NormalizeDriveId(string? raw, bool allowEmpty = false)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return allowEmpty ? string.Empty : "root";

            string trimmed = raw.Trim();
            if (trimmed.Contains("drive.google.com", StringComparison.OrdinalIgnoreCase))
            {
                var match = Regex.Match(trimmed, @"folders/([a-zA-Z0-9_-]+)");
                if (match.Success) return match.Groups[1].Value;
            }
            return trimmed;
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        protected bool SetField<T>(ref T field, T value, [CallerMemberName] string? prop = null)
        {
            if (EqualityComparer<T>.Default.Equals(field, value)) return false;
            field = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
            if (prop is nameof(RemoteParentFolderId) or nameof(RemoteTargetFolderName) or nameof(SyncDirectlyIntoParent) or nameof(RemoteDisplayPath))
            {
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(EffectiveSummary)));
            }
            return true;
        }
    }

    public class GDriveSettings
    {
        public string ClientId { get; set; } = string.Empty;
        public string ClientSecret { get; set; } = string.Empty;
        public string CredentialsJsonPath { get; set; } = string.Empty;
        public string ApiKey { get; set; } = string.Empty;

        private string _defaultRemoteRootId = "root";
        public string DefaultRemoteRootId
        {
            get => _defaultRemoteRootId;
            set => _defaultRemoteRootId = GDriveFolderMapping.NormalizeDriveId(value, allowEmpty: false);
        }

        public string DefaultRemoteRootName { get; set; } = "My Drive";

        public GDriveSyncMode Mode { get; set; } = GDriveSyncMode.UploadOnly;
        public GDriveConflictStrategy ConflictPolicy { get; set; } = GDriveConflictStrategy.SkipIfRemoteNewer;
        public bool FollowSymlinks { get; set; } = true;
        public bool EnableRealtimeWatcher { get; set; } = true;
        public bool AutoConnectOnStartup { get; set; } = true;
        public bool DeleteRemoteOnLocalDelete { get; set; } = false;
        public bool DeleteLocalOnRemoteDelete { get; set; } = false;

        /// <summary>
        /// Periodic lightweight Google Drive Changes API poll interval in minutes (0 = manual/startup only).
        /// </summary>
        public int RemotePollIntervalMinutes { get; set; } = 0;

        /// <summary>
        /// Slow Wi-Fi protection: files larger than this limit (MB) are skipped. 0 = unlimited.
        /// </summary>
        public int MaxFileSizeMb { get; set; } = 100;

        /// <summary>
        /// Google Drive API quota baselines and alert thresholds (used for estimated local accounting).
        /// </summary>
        public int QuotaUserLimitPerMinute { get; set; } = 325_000;
        public int QuotaProjectLimitPerMinute { get; set; } = 1_000_000;
        public int QuotaWarningThresholdPercent { get; set; } = 80;
        public int QuotaCriticalThresholdPercent { get; set; } = 95;

        public string ExcludeFolderNames { get; set; } =
            ".git, .vs, .idea, node_modules, bin, obj, $RECYCLE.BIN, System Volume Information, Cache, Code Cache, GPUCache, Temp, __pycache__";

        public string ExcludeExtensions { get; set; } =
            ".tmp, .bak, .log, .vhdx, .vhd, .vmdk, .iso, .img, .ds_store, desktop.ini, thumbs.db, .db-wal, .db-shm, .db-journal, .sqlite-wal, .sqlite-shm, .sqlite-journal, .lock, .pending";

        public List<GDriveFolderMapping> FolderMappings { get; set; } = [];

        public DateTime? LastSyncUtc { get; set; }
        public string LastSyncSummary { get; set; } = "Never run";

        public static string ConfigDir
        {
            get
            {
                string appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                string dir = Path.Combine(appData, "SmartBackupEngine");
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                return dir;
            }
        }

        public static string SettingsFilePath => Path.Combine(ConfigDir, "gdrive_settings.json");
        public static string TokenStoreDir => Path.Combine(ConfigDir, "gdrive_token_data");
        public static string IndexDbPath => Path.Combine(ConfigDir, "gdrive_index.db");
        public static string OffsiteScanResultsPath => Path.Combine(ConfigDir, "offsite_scan_results.json");

        public static GDriveSettings Load()
        {
            try
            {
                if (File.Exists(SettingsFilePath))
                {
                    string json = File.ReadAllText(SettingsFilePath);
                    var loaded = JsonSerializer.Deserialize<GDriveSettings>(json);
                    if (loaded != null)
                    {
                        DeduplicateMappings(loaded);
                        return loaded;
                    }
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn("GDRIVE", $"Failed to load gdrive_settings.json: {ex.Message}");
            }

            // First-time load: attempt seamless migration from legacy GDriveSync installation
            var settings = new GDriveSettings();
            if (TryMigrateFromLegacyGDriveSync(settings, out string migrationSummary))
            {
                AppLogger.Info("GDRIVE", $"Auto-migrated legacy GDriveSync config: {migrationSummary}");
            }
            settings.Save();
            return settings;
        }

        public void Save()
        {
            try
            {
                DeduplicateMappings(this);
                string json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(SettingsFilePath, json);
            }
            catch (Exception ex)
            {
                AppLogger.Warn("GDRIVE", $"Failed to save gdrive_settings.json: {ex.Message}");
            }
        }

        private static void DeduplicateMappings(GDriveSettings settings)
        {
            settings.FolderMappings ??= [];
            settings.FolderMappings = settings.FolderMappings
                .Where(m => !string.IsNullOrWhiteSpace(m.LocalPath))
                .GroupBy(m => m.LocalPath.Trim().TrimEnd('\\'), StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .ToList();
        }

        public static bool TryMigrateFromLegacyGDriveSync(GDriveSettings target, out string summary)
        {
            summary = string.Empty;
            try
            {
                string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                string legacySettingsPath = Path.Combine(localAppData, "GDriveSync", "settings.json");
                string legacyTokenDir = Path.Combine(localAppData, "xPrograms", "GDriveSync", "token_data");

                bool migratedAnything = false;
                var notes = new List<string>();

                if (File.Exists(legacySettingsPath))
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(legacySettingsPath));
                    var root = doc.RootElement;

                    if (root.TryGetProperty("ClientId", out var cid) && cid.ValueKind == JsonValueKind.String)
                        target.ClientId = cid.GetString() ?? string.Empty;
                    if (root.TryGetProperty("ClientSecret", out var csec) && csec.ValueKind == JsonValueKind.String)
                        target.ClientSecret = csec.GetString() ?? string.Empty;
                    if (root.TryGetProperty("CredentialsJsonPath", out var cjson) && cjson.ValueKind == JsonValueKind.String)
                        target.CredentialsJsonPath = cjson.GetString() ?? string.Empty;
                    if (root.TryGetProperty("ApiKey", out var akey) && akey.ValueKind == JsonValueKind.String)
                        target.ApiKey = akey.GetString() ?? string.Empty;

                    if (root.TryGetProperty("RemoteFolderId", out var rId) && rId.ValueKind == JsonValueKind.String)
                    {
                        string val = GDriveFolderMapping.NormalizeDriveId(rId.GetString(), allowEmpty: false);
                        target.DefaultRemoteRootId = val;
                        target.DefaultRemoteRootName = val == "root" ? "My Drive" : $"Folder ({val[..Math.Min(8, val.Length)]}...)";
                    }

                    // Enforce safe UploadOnly + 100MB slow-Wi-Fi limit by default
                    target.Mode = GDriveSyncMode.UploadOnly;
                    target.MaxFileSizeMb = 100;

                    if (root.TryGetProperty("FolderMappings", out var maps) && maps.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var m in maps.EnumerateArray())
                        {
                            string localPath = m.TryGetProperty("LocalPath", out var lp) ? (lp.GetString() ?? "") : "";
                            if (string.IsNullOrWhiteSpace(localPath)) continue;

                            string folderName = Path.GetFileName(localPath.TrimEnd('\\', '/'));
                            string displayName = m.TryGetProperty("DisplayName", out var dn) && !string.IsNullOrWhiteSpace(dn.GetString())
                                ? dn.GetString()!
                                : folderName;
                            bool isEnabled = !m.TryGetProperty("IsEnabled", out var en) || en.GetBoolean();

                            string mapRemoteId = m.TryGetProperty("RemoteFolderId", out var mr)
                                ? GDriveFolderMapping.NormalizeDriveId(mr.GetString(), allowEmpty: true)
                                : string.Empty;

                            // Map Personal directly to My Drive > Personal (root > Personal)
                            bool isPersonal = string.Equals(folderName, "Personal", StringComparison.OrdinalIgnoreCase);
                            string parentId = isPersonal
                                ? "root"
                                : (string.IsNullOrWhiteSpace(mapRemoteId) ? target.DefaultRemoteRootId : mapRemoteId);

                            string remoteDisplay = parentId == "root"
                                ? $"My Drive / {folderName}"
                                : $"{target.DefaultRemoteRootName} / {folderName}";

                            target.FolderMappings.Add(new GDriveFolderMapping
                            {
                                LocalPath = localPath,
                                DisplayName = displayName,
                                RemoteParentFolderId = parentId,
                                RemoteTargetFolderName = folderName,
                                SyncDirectlyIntoParent = false,
                                RemoteDisplayPath = remoteDisplay,
                                FollowSymlinks = true,
                                IsEnabled = isEnabled
                            });
                        }
                    }

                    DeduplicateMappings(target);
                    migratedAnything = !string.IsNullOrWhiteSpace(target.ClientId) || target.FolderMappings.Count > 0;
                    notes.Add($"{target.FolderMappings.Count} folder mapping(s)");
                }

                if (Directory.Exists(legacyTokenDir))
                {
                    Directory.CreateDirectory(TokenStoreDir);
                    int copied = 0;
                    foreach (var file in Directory.GetFiles(legacyTokenDir))
                    {
                        string dest = Path.Combine(TokenStoreDir, Path.GetFileName(file));
                        if (!File.Exists(dest))
                        {
                            File.Copy(file, dest, overwrite: false);
                            copied++;
                        }
                    }
                    if (copied > 0)
                    {
                        migratedAnything = true;
                        notes.Add($"{copied} OAuth token file(s)");
                    }
                }

                summary = string.Join(", ", notes);
                return migratedAnything;
            }
            catch (Exception ex)
            {
                summary = ex.Message;
                return false;
            }
        }

        public static bool TryImportFromRclone(GDriveSettings target, out string summary)
        {
            summary = string.Empty;
            try
            {
                string[] candidates =
                [
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "rclone", "rclone.conf"),
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "rclone", "rclone.conf")
                ];

                string? confPath = candidates.FirstOrDefault(File.Exists);
                if (confPath == null)
                {
                    summary = "No rclone.conf found.";
                    return false;
                }

                bool inDriveSection = false;
                string? foundClientId = null;
                string? foundClientSecret = null;

                foreach (var rawLine in File.ReadAllLines(confPath))
                {
                    string line = rawLine.Trim();
                    if (string.IsNullOrEmpty(line) || line.StartsWith('#') || line.StartsWith(';')) continue;
                    if (line.StartsWith('[') && line.EndsWith(']'))
                    {
                        inDriveSection = false;
                        continue;
                    }

                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    string key = line[..eq].Trim();
                    string val = line[(eq + 1)..].Trim();

                    if (key.Equals("type", StringComparison.OrdinalIgnoreCase) && val.Equals("drive", StringComparison.OrdinalIgnoreCase))
                    {
                        inDriveSection = true;
                        continue;
                    }

                    if (inDriveSection)
                    {
                        if (key.Equals("client_id", StringComparison.OrdinalIgnoreCase)) foundClientId = val;
                        else if (key.Equals("client_secret", StringComparison.OrdinalIgnoreCase)) foundClientSecret = val;
                    }
                }

                if (!string.IsNullOrWhiteSpace(foundClientId) && !string.IsNullOrWhiteSpace(foundClientSecret))
                {
                    target.ClientId = foundClientId;
                    target.ClientSecret = foundClientSecret;
                    summary = "Imported Google Drive Client ID & Secret from rclone.conf.";
                    return true;
                }

                summary = "No Google Drive client_id/client_secret found in rclone.conf.";
                return false;
            }
            catch (Exception ex)
            {
                summary = ex.Message;
                return false;
            }
        }
    }
}
