using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using xBackup.Models;

namespace xBackup
{
    public enum LocalChangeDetectionMode
    {
        FastMetadata,
        VerifySourceHash
    }

    public interface IBackupFileSystem
    {
        bool FileExists(string path);
        bool DirectoryExists(string path);
        void CreateDirectory(string path);
        void DeleteFile(string path);
        void DeleteDirectory(string path, bool recursive);
        void MoveFile(string source, string destination, bool overwrite);
        Stream OpenRead(string path);
        Stream CreateWrite(string path);
        (long Length, DateTime LastWriteUtc) GetFileMetadata(string path);
        void SetLastWriteTimeUtc(string path, DateTime utc);
        IEnumerable<string> EnumerateFiles(string path);
        IEnumerable<string> EnumerateDirectories(string path);
        FileAttributes GetAttributes(string path);
        long GetAvailableFreeSpace(string rootPath);
    }

    public sealed class DefaultBackupFileSystem : IBackupFileSystem
    {
        public static readonly DefaultBackupFileSystem Instance = new();

        public bool FileExists(string path) => File.Exists(path);
        public bool DirectoryExists(string path) => Directory.Exists(path);
        public void CreateDirectory(string path) => Directory.CreateDirectory(path);
        public void DeleteFile(string path) => File.Delete(path);
        public void DeleteDirectory(string path, bool recursive) => Directory.Delete(path, recursive);
        public void MoveFile(string source, string destination, bool overwrite) => File.Move(source, destination, overwrite);
        public Stream OpenRead(string path) => new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 81920, FileOptions.SequentialScan);
        public Stream CreateWrite(string path) => new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 81920);
        public (long Length, DateTime LastWriteUtc) GetFileMetadata(string path)
        {
            var fi = new FileInfo(path);
            return (fi.Length, fi.LastWriteTimeUtc);
        }
        public void SetLastWriteTimeUtc(string path, DateTime utc) => File.SetLastWriteTimeUtc(path, utc);
        public IEnumerable<string> EnumerateFiles(string path) => Directory.GetFiles(path);
        public IEnumerable<string> EnumerateDirectories(string path) => Directory.GetDirectories(path);
        public FileAttributes GetAttributes(string path) => File.GetAttributes(path);
        public long GetAvailableFreeSpace(string rootPath) => new DriveInfo(rootPath).AvailableFreeSpace;
    }

    public sealed class LocalBackupOptions
    {
        public string BackupRootDirectory { get; set; } = string.Empty;
        public IReadOnlyList<string> SourceRoots { get; set; } = [];
        public Func<string, bool> IsPathIncluded { get; set; } = _ => true;
        public Func<string, bool> IsExactPathIncluded { get; set; } = _ => false;
        public Func<string, bool> HasIncludedChildren { get; set; } = _ => false;
        public Func<string, bool, bool> IsPathExcluded { get; set; } = (_, _) => false;
        public bool ApplyDefaultExclusions { get; set; } = true;
        public LocalChangeDetectionMode ChangeDetectionMode { get; set; } = LocalChangeDetectionMode.FastMetadata;
        public bool EnableTransparentCompression { get; set; } = false;
        public int RetentionDays { get; set; } = 90;
        public bool RunRetentionAfterBackup { get; set; } = true;
        public long MinimumFreeSpaceBytes { get; set; } = 256L * 1024 * 1024;
        public Func<DateTime> UtcNowProvider { get; set; } = () => DateTime.UtcNow;
        public Func<DateTime> LocalNowProvider { get; set; } = () => DateTime.Now;
        public int MaxMidCopyRetries { get; set; } = 2;

        // Optional checkpoint / resume support
        public List<string>? ResumedFilesToProcess { get; set; }
        public int ResumedStartIndex { get; set; }
        public long InitialBackedUpCount { get; set; }
        public long InitialUpToDateCount { get; set; }
        public long InitialLockedCount { get; set; }
        public long InitialBytesCopied { get; set; }
    }

    public sealed class LocalBackupProgress
    {
        public string CurrentFile { get; init; } = string.Empty;
        public int CurrentIndex { get; init; }
        public int TotalFiles { get; init; }
        public long BackedUpCount { get; init; }
        public long UpToDateCount { get; init; }
        public long LockedCount { get; init; }
        public long BytesCopied { get; init; }
        public string? StatusOverride { get; init; }
    }

    public sealed class LocalBackupResult
    {
        public int SnapshotId { get; set; }
        public string SnapshotFolderName { get; set; } = string.Empty;
        public bool Completed { get; set; }
        public bool AbortedLowSpace { get; set; }
        public bool AbortedNoFiles { get; set; }
        public long ScannedCount { get; set; }
        public long BackedUpCount { get; set; }
        public long UpToDateCount { get; set; }
        public long LockedOrSkippedCount { get; set; }
        public long DeletedCount { get; set; }
        public long BytesCopied { get; set; }
        public List<string> InaccessibleRoots { get; } = [];
        public List<string> Errors { get; } = [];
        public RetentionResult? Retention { get; set; }
    }

    public sealed class LocalBackupEngine
    {
        private readonly IBackupFileSystem _fs;
        private readonly Action<string>? _postCopyTransform;

        public LocalBackupEngine(IBackupFileSystem? fileSystem = null, Action<string>? postCopyTransform = null)
        {
            _fs = fileSystem ?? DefaultBackupFileSystem.Instance;
            _postCopyTransform = postCopyTransform;
        }

        public LocalBackupResult RunSnapshot(
            BackupCatalog catalog,
            LocalBackupOptions options,
            CancellationToken cancellationToken,
            Action<string, string>? log = null,
            Action<LocalBackupProgress>? onProgress = null,
            Action<int, List<string>, long, long, long, long>? onBeforeCancellationThrow = null,
            Action<int>? onDiscoveryComplete = null)
        {
            var result = new LocalBackupResult();

            string backupRoot = options.BackupRootDirectory;

            // 1. Clean up incomplete/failed snapshots & orphaned temp files FIRST
            // so recovery still works even when the container has 0 bytes free.
            var retentionEngine = new RetentionEngine(_fs);
            if (options.ResumedFilesToProcess == null)
            {
                retentionEngine.CleanupFailedSnapshots(catalog, backupRoot, log);
                catalog.MarkAbandonedSnapshotsFailed();
            }

            // 2. Pre-flight container free-space check
            if (options.MinimumFreeSpaceBytes > 0)
            {
                try
                {
                    long freeBytes = _fs.GetAvailableFreeSpace(backupRoot);
                    if (freeBytes < options.MinimumFreeSpaceBytes)
                    {
                        result.AbortedLowSpace = true;
                        log?.Invoke("ERROR", $"Backup container free space ({freeBytes:N0} B) is below minimum required ({options.MinimumFreeSpaceBytes:N0} B).");
                        return result;
                    }
                }
                catch { }
            }

            DateTime localNow = options.LocalNowProvider();
            DateTime utcNow = options.UtcNowProvider();
            string snapshotFolderName = $"Snapshot_{localNow:yyyy-MM-dd_HHmmss}";
            string activeSnapshotDir = Path.Combine(backupRoot, snapshotFolderName);
            while (_fs.DirectoryExists(activeSnapshotDir))
            {
                localNow = localNow.AddSeconds(1);
                snapshotFolderName = $"Snapshot_{localNow:yyyy-MM-dd_HHmmss}";
                activeSnapshotDir = Path.Combine(backupRoot, snapshotFolderName);
            }

            var snapshot = catalog.CreateSnapshot(localNow, utcNow);
            result.SnapshotId = snapshot.Id;
            result.SnapshotFolderName = snapshotFolderName;
            _fs.CreateDirectory(activeSnapshotDir);
            log?.Invoke("INFO", $"Created snapshot folder: {snapshotFolderName}");

            var filesToProcess = new List<string>();
            var availableRoots = new List<string>();
            var inaccessibleDirs = new List<string>();
            long scannedCount = 0;

            if (options.ResumedFilesToProcess != null)
            {
                filesToProcess.AddRange(options.ResumedFilesToProcess);
                scannedCount = filesToProcess.Count;
                foreach (var root in options.SourceRoots)
                {
                    if (_fs.DirectoryExists(root)) availableRoots.Add(NormalizePrefix(root));
                    else result.InaccessibleRoots.Add(NormalizePrefix(root));
                }
            }
            else
            {
                foreach (var sourceRoot in options.SourceRoots)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!_fs.DirectoryExists(sourceRoot))
                    {
                        result.InaccessibleRoots.Add(NormalizePrefix(sourceRoot));
                        log?.Invoke("WARN", $"Selected source root is not available: {sourceRoot}");
                        continue;
                    }

                    int beforeErrs = inaccessibleDirs.Count;
                    availableRoots.Add(NormalizePrefix(sourceRoot));
                    DiscoverFilesRecursively(
                        sourceRoot,
                        filesToProcess,
                        ref scannedCount,
                        options,
                        inaccessibleDirs,
                        result.Errors,
                        cancellationToken);

                    if (inaccessibleDirs.Count > beforeErrs)
                    {
                        log?.Invoke("WARN", $"Some directories under '{sourceRoot}' could not be enumerated; deletion tracking will skip those paths.");
                    }
                }
            }

            result.ScannedCount = filesToProcess.Count;
            onDiscoveryComplete?.Invoke(filesToProcess.Count);

            bool allRootsInaccessible = options.SourceRoots.Count > 0 && availableRoots.Count == 0;
            if (allRootsInaccessible || (filesToProcess.Count == 0 && options.SourceRoots.Count > 0 && result.InaccessibleRoots.Count > 0))
            {
                result.AbortedNoFiles = true;
                log?.Invoke("ERROR", "Discovery matched 0 files or all selected source roots were inaccessible — aborting snapshot to prevent false deletions.");
                catalog.UpdateSnapshotStatus(snapshot.Id, SnapshotStatus.Failed);
                TryDeleteEmptyDir(activeSnapshotDir);
                return result;
            }

            int startIndex = options.ResumedStartIndex;
            if (startIndex > 0)
            {
                result.BackedUpCount = options.InitialBackedUpCount;
                result.UpToDateCount = options.InitialUpToDateCount;
                result.LockedOrSkippedCount = options.InitialLockedCount;
                result.BytesCopied = options.InitialBytesCopied;
            }

            var seenFileIds = new HashSet<int>();

            using (var tx = catalog.BeginTransaction())
            {
                if (startIndex > 0)
                {
                    for (int j = 0; j < startIndex && j < filesToProcess.Count; j++)
                    {
                        var prevFile = catalog.GetOrCreateFile(filesToProcess[j], tx);
                        seenFileIds.Add(prevFile.Id);
                        catalog.AdoptFileVersionToSnapshot(prevFile.Id, snapshot.Id, tx);
                    }
                }

                int uncommittedCount = 0;
                for (int i = startIndex; i < filesToProcess.Count; i++)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        try { tx.Commit(); } catch { }
                        onBeforeCancellationThrow?.Invoke(
                            i,
                            filesToProcess,
                            result.BackedUpCount,
                            result.UpToDateCount,
                            result.LockedOrSkippedCount,
                            result.BytesCopied);
                        catalog.UpdateSnapshotStatus(snapshot.Id, SnapshotStatus.Failed);
                        cancellationToken.ThrowIfCancellationRequested();
                    }

                    string file = filesToProcess[i];
                    int currentIndex = i + 1;
                    if (currentIndex % 100 == 0 || currentIndex == filesToProcess.Count)
                    {
                        onProgress?.Invoke(new LocalBackupProgress
                        {
                            CurrentFile = file,
                            CurrentIndex = currentIndex,
                            TotalFiles = filesToProcess.Count,
                            BackedUpCount = result.BackedUpCount,
                            UpToDateCount = result.UpToDateCount,
                            LockedCount = result.LockedOrSkippedCount,
                            BytesCopied = result.BytesCopied
                        });
                    }

                    (long Length, DateTime LastWriteUtc) metaBefore;
                    try
                    {
                        if (!_fs.FileExists(file)) continue;
                        metaBefore = _fs.GetFileMetadata(file);
                    }
                    catch (Exception ex)
                    {
                        result.LockedOrSkippedCount++;
                        result.Errors.Add($"-> {file} | Reason: {ex.Message}");
                        continue;
                    }

                    var catalogFile = catalog.GetOrCreateFile(file, tx);
                    seenFileIds.Add(catalogFile.Id);
                    var latestVersion = catalog.GetLatestVersion(catalogFile.Id);

                    bool needsCopy = true;
                    ChangeType changeType = ChangeType.New;

                    if (latestVersion != null && latestVersion.ChangeType != ChangeType.Deleted && !latestVersion.IsCorrupted)
                    {
                        bool sizeMatch = latestVersion.Size == metaBefore.Length;
                        bool dateMatch = latestVersion.LastWriteUtc.ToUniversalTime().Ticks == metaBefore.LastWriteUtc.ToUniversalTime().Ticks;

                        if (sizeMatch && dateMatch)
                        {
                            if (options.ChangeDetectionMode == LocalChangeDetectionMode.VerifySourceHash &&
                                !string.IsNullOrWhiteSpace(latestVersion.Hash))
                            {
                                try
                                {
                                    string sourceHash = ComputeStreamSha256(file, cancellationToken);
                                    if (string.Equals(sourceHash, latestVersion.Hash, StringComparison.OrdinalIgnoreCase))
                                    {
                                        needsCopy = false;
                                    }
                                    else
                                    {
                                        changeType = ChangeType.Modified;
                                    }
                                }
                                catch (OperationCanceledException)
                                {
                                    try { tx.Rollback(); } catch { }
                                    throw;
                                }
                                catch (Exception ex)
                                {
                                    result.LockedOrSkippedCount++;
                                    result.Errors.Add($"-> {file} | Reason: {ex.Message}");
                                    continue;
                                }
                            }
                            else
                            {
                                needsCopy = false;
                            }
                        }
                        else
                        {
                            changeType = ChangeType.Modified;
                        }
                    }

                    if (!needsCopy)
                    {
                        result.UpToDateCount++;
                        continue;
                    }

                    string relativeStructurePath = MapToBackupPath(file);
                    string destFilePath = Path.Combine(activeSnapshotDir, relativeStructurePath);

                    if (TryCopyFileVerified(file, destFilePath, options.MaxMidCopyRetries, cancellationToken, out string hash, out long copiedSize, out DateTime copiedMtimeUtc, out string? copyError))
                    {
                        if (options.EnableTransparentCompression)
                        {
                            (_postCopyTransform ?? CompressFileTransparently).Invoke(destFilePath);
                        }

                        catalog.AddFileVersion(new FileVersion
                        {
                            FileId = catalogFile.Id,
                            SnapshotId = snapshot.Id,
                            BackupPath = Path.Combine(snapshotFolderName, relativeStructurePath),
                            Size = copiedSize,
                            LastWriteUtc = copiedMtimeUtc,
                            Hash = hash,
                            ChangeType = changeType
                        }, tx);

                        result.BytesCopied += copiedSize;
                        result.BackedUpCount++;
                        uncommittedCount++;

                        if (uncommittedCount >= 2000)
                        {
                            tx.Commit();
                            uncommittedCount = 0;
                        }
                    }
                    else
                    {
                        result.LockedOrSkippedCount++;
                        if (!string.IsNullOrEmpty(copyError))
                        {
                            result.Errors.Add($"-> {file} | Reason: {copyError}");
                        }
                    }
                }

                tx.Commit();
            }

            // 3. Fast scoped deletion tracking (never treat files under inaccessible roots/dirs as deleted)
            onProgress?.Invoke(new LocalBackupProgress
            {
                StatusOverride = "Checking for deleted files...",
                CurrentIndex = filesToProcess.Count,
                TotalFiles = filesToProcess.Count,
                BackedUpCount = result.BackedUpCount,
                UpToDateCount = result.UpToDateCount,
                LockedCount = result.LockedOrSkippedCount,
                BytesCopied = result.BytesCopied
            });
            log?.Invoke("INFO", "Checking catalog for deleted files...");

            if (options.ResumedFilesToProcess == null || availableRoots.Count > 0)
            {
                var latestActiveFiles = catalog.GetLatestFiles();
                if (latestActiveFiles.Count > 0)
                {
                    using var delTx = catalog.BeginTransaction();
                    foreach (var (f, v) in latestActiveFiles)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (seenFileIds.Contains(f.Id)) continue;

                        if (!IsUnderAnyPrefix(f.SourcePath, availableRoots)) continue;
                        if (IsUnderAnyPrefix(f.SourcePath, result.InaccessibleRoots)) continue;
                        if (IsUnderAnyPrefix(f.SourcePath, inaccessibleDirs)) continue;
                        if (!options.IsPathIncluded(f.SourcePath) || options.IsPathExcluded(f.SourcePath, false)) continue;

                        catalog.AddFileVersion(new FileVersion
                        {
                            FileId = f.Id,
                            SnapshotId = snapshot.Id,
                            ChangeType = ChangeType.Deleted
                        }, delTx);
                        result.DeletedCount++;
                    }
                    delTx.Commit();
                }
            }

            onProgress?.Invoke(new LocalBackupProgress
            {
                StatusOverride = "Finalizing snapshot catalog...",
                CurrentIndex = filesToProcess.Count,
                TotalFiles = filesToProcess.Count,
                BackedUpCount = result.BackedUpCount,
                UpToDateCount = result.UpToDateCount,
                LockedCount = result.LockedOrSkippedCount,
                BytesCopied = result.BytesCopied
            });

            catalog.UpdateSnapshotStatus(snapshot.Id, SnapshotStatus.Complete, options.UtcNowProvider());
            result.Completed = true;

            if (options.RunRetentionAfterBackup && options.RetentionDays > 0)
            {
                onProgress?.Invoke(new LocalBackupProgress
                {
                    StatusOverride = "Running retention engine (consolidating expired snapshots)...",
                    CurrentIndex = filesToProcess.Count,
                    TotalFiles = filesToProcess.Count,
                    BackedUpCount = result.BackedUpCount,
                    UpToDateCount = result.UpToDateCount,
                    LockedCount = result.LockedOrSkippedCount,
                    BytesCopied = result.BytesCopied
                });
                log?.Invoke("INFO", "Running retention engine...");

                result.Retention = retentionEngine.RunRetention(
                    catalog,
                    backupRoot,
                    options.RetentionDays,
                    options.UtcNowProvider(),
                    cancellationToken,
                    log,
                    onStatus: statusMsg => onProgress?.Invoke(new LocalBackupProgress
                    {
                        StatusOverride = $"Retention: {statusMsg}",
                        CurrentIndex = filesToProcess.Count,
                        TotalFiles = filesToProcess.Count,
                        BackedUpCount = result.BackedUpCount,
                        UpToDateCount = result.UpToDateCount,
                        LockedCount = result.LockedOrSkippedCount,
                        BytesCopied = result.BytesCopied
                    }));
            }

            return result;
        }

        private bool TryCopyFileVerified(
            string sourcePath,
            string destFilePath,
            int maxRetries,
            CancellationToken ct,
            out string hash,
            out long copiedSize,
            out DateTime copiedMtimeUtc,
            out string? error)
        {
            hash = string.Empty;
            copiedSize = 0;
            copiedMtimeUtc = DateTime.MinValue;
            error = null;

            string tempFilePath = destFilePath + ".tmp";
            int attempts = Math.Max(1, maxRetries + 1);

            for (int attempt = 1; attempt <= attempts; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var metaBefore = _fs.GetFileMetadata(sourcePath);
                    string? parentDir = Path.GetDirectoryName(destFilePath);
                    if (!string.IsNullOrEmpty(parentDir) && !_fs.DirectoryExists(parentDir))
                    {
                        _fs.CreateDirectory(parentDir);
                    }

                    long totalRead = 0;
                    string computedHash;
                    using (var sourceStream = _fs.OpenRead(sourcePath))
                    using (var destStream = _fs.CreateWrite(tempFilePath))
                    using (var sha256 = SHA256.Create())
                    {
                        byte[] buffer = new byte[81920];
                        int bytesRead;
                        while ((bytesRead = sourceStream.Read(buffer, 0, buffer.Length)) > 0)
                        {
                            ct.ThrowIfCancellationRequested();
                            sha256.TransformBlock(buffer, 0, bytesRead, buffer, 0);
                            destStream.Write(buffer, 0, bytesRead);
                            totalRead += bytesRead;
                        }
                        sha256.TransformFinalBlock(buffer, 0, 0);
                        computedHash = BitConverter.ToString(sha256.Hash!).Replace("-", "").ToLowerInvariant();
                    }

                    var metaAfter = _fs.GetFileMetadata(sourcePath);
                    bool changedDuringRead =
                        totalRead != metaBefore.Length ||
                        metaAfter.Length != metaBefore.Length ||
                        metaAfter.LastWriteUtc.ToUniversalTime().Ticks != metaBefore.LastWriteUtc.ToUniversalTime().Ticks;

                    if (changedDuringRead)
                    {
                        TryDeleteFile(tempFilePath);
                        if (attempt < attempts)
                        {
                            continue;
                        }
                        error = "Source file changed while being copied.";
                        return false;
                    }

                    _fs.MoveFile(tempFilePath, destFilePath, overwrite: true);
                    _fs.SetLastWriteTimeUtc(destFilePath, metaAfter.LastWriteUtc.ToUniversalTime());

                    hash = computedHash;
                    copiedSize = totalRead;
                    copiedMtimeUtc = metaAfter.LastWriteUtc.ToUniversalTime();
                    return true;
                }
                catch (OperationCanceledException)
                {
                    TryDeleteFile(tempFilePath);
                    throw;
                }
                catch (Exception ex)
                {
                    TryDeleteFile(tempFilePath);
                    if (attempt >= attempts)
                    {
                        error = ex.Message;
                        return false;
                    }
                }
            }

            error = "Copy failed after retries.";
            return false;
        }

        private string ComputeStreamSha256(string filePath, CancellationToken ct)
        {
            using var stream = _fs.OpenRead(filePath);
            using var sha256 = SHA256.Create();
            byte[] buffer = new byte[81920];
            int bytesRead;
            while ((bytesRead = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                ct.ThrowIfCancellationRequested();
                sha256.TransformBlock(buffer, 0, bytesRead, buffer, 0);
            }
            sha256.TransformFinalBlock(buffer, 0, 0);
            return BitConverter.ToString(sha256.Hash!).Replace("-", "").ToLowerInvariant();
        }

        private void DiscoverFilesRecursively(
            string currentDir,
            List<string> files,
            ref long scannedCount,
            LocalBackupOptions options,
            List<string> inaccessibleDirs,
            List<string> errorReport,
            CancellationToken cancellationToken,
            bool ancestorFullyIncluded = false)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (_fs.GetAttributes(currentDir).HasFlag(FileAttributes.ReparsePoint)) return;
            }
            catch { return; }

            if (options.ApplyDefaultExclusions && GlobalExclusions.IsDefaultExcluded(currentDir, isDirectory: true)) return;

            bool isFullyIncluded = ancestorFullyIncluded || options.IsExactPathIncluded(currentDir);
            bool hasIncludedChildren = !isFullyIncluded && options.HasIncludedChildren(currentDir);

            if (!isFullyIncluded && !hasIncludedChildren) return;
            if (isFullyIncluded && options.IsPathExcluded(currentDir, true)) return;

            try
            {
                foreach (var f in _fs.EnumerateFiles(currentDir))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    scannedCount++;
                    try
                    {
                        var attrs = _fs.GetAttributes(f);
                        if (attrs.HasFlag(FileAttributes.ReparsePoint)) continue;
                        if (attrs.HasFlag(FileAttributes.System)) continue;
                    }
                    catch { continue; }

                    bool fileIncluded = isFullyIncluded || options.IsExactPathIncluded(f);
                    if (fileIncluded && !options.IsPathExcluded(f, false))
                    {
                        files.Add(f);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception dirEx)
            {
                scannedCount++;
                inaccessibleDirs.Add(NormalizePrefix(currentDir));
                errorReport.Add($"-> Scope Folder Lock: {currentDir} | {dirEx.Message}");
                return;
            }

            try
            {
                foreach (var d in _fs.EnumerateDirectories(currentDir))
                {
                    DiscoverFilesRecursively(d, files, ref scannedCount, options, inaccessibleDirs, errorReport, cancellationToken, isFullyIncluded);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception subEx)
            {
                inaccessibleDirs.Add(NormalizePrefix(currentDir));
                errorReport.Add($"-> Subfolder Lock: {currentDir} | {subEx.Message}");
            }
        }

        private void TryDeleteFile(string path)
        {
            try { if (_fs.FileExists(path)) _fs.DeleteFile(path); } catch { }
        }

        private void TryDeleteEmptyDir(string dir)
        {
            try
            {
                if (_fs.DirectoryExists(dir) &&
                    !_fs.EnumerateFiles(dir).Any() &&
                    !_fs.EnumerateDirectories(dir).Any())
                {
                    _fs.DeleteDirectory(dir, recursive: false);
                }
            }
            catch { }
        }

        private static string NormalizePrefix(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return string.Empty;
            string p = path.Trim().Replace('/', '\\');
            if (!p.EndsWith("\\", StringComparison.Ordinal)) p += "\\";
            return p;
        }

        private static bool IsUnderAnyPrefix(string fullPath, List<string> prefixes)
        {
            if (prefixes.Count == 0 || string.IsNullOrWhiteSpace(fullPath)) return false;
            string normFile = fullPath.Replace('/', '\\');
            foreach (var prefix in prefixes)
            {
                if (normFile.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    return true;
                if (string.Equals(normFile + "\\", prefix, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        public static string MapToBackupPath(string fullPath)
        {
            if (fullPath.Length >= 3 && fullPath[1] == ':' && fullPath[2] == '\\')
                return Path.Combine(char.ToUpperInvariant(fullPath[0]).ToString(), fullPath[3..]);
            return fullPath;
        }

        public static void CompressFileTransparently(string filePath)
        {
            try
            {
                string ext = Path.GetExtension(filePath).ToLowerInvariant();
                string[] skipExtensions = [".zip", ".7z", ".rar", ".gz", ".iso", ".png", ".jpg", ".jpeg", ".mp4", ".mov", ".mp3", ".exe", ".msi"];
                if (skipExtensions.Contains(ext)) return;

                var psi = new ProcessStartInfo
                {
                    FileName = "compact.exe",
                    Arguments = $"/c /i /exe:lzx \"{filePath}\"",
                    CreateNoWindow = true,
                    UseShellExecute = false
                };
                using var process = Process.Start(psi);
                process?.WaitForExit(15000);
            }
            catch { }
        }
    }
}
