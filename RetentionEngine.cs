using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using xBackup.Models;

namespace xBackup
{
    public sealed class RetentionResult
    {
        public int RetainedSnapshotCount { get; set; }
        public int ExpiredSnapshotCount { get; set; }
        public int PrunedSnapshotCount { get; set; }
        public int PromotedVersionsCount { get; set; }
        public long ReclaimedBytes { get; set; }
        public List<string> Failures { get; } = [];
        public bool Succeeded => Failures.Count == 0;
    }

    public sealed class RetentionEngine
    {
        private readonly IBackupFileSystem _fs;

        public RetentionEngine(IBackupFileSystem? fileSystem = null)
        {
            _fs = fileSystem ?? DefaultBackupFileSystem.Instance;
        }

        public RetentionResult RunRetention(
            BackupCatalog catalog,
            string backupRoot,
            int retentionDays,
            DateTime utcNow,
            CancellationToken ct,
            Action<string, string>? log = null,
            Action<string>? onStatus = null)
        {
            var result = new RetentionResult();
            DateTime utcNowNormalized = utcNow.Kind == DateTimeKind.Utc ? utcNow : utcNow.ToUniversalTime();

            var completedSnapshots = catalog.GetCompletedSnapshots()
                .OrderBy(s => s.Id)
                .ToList();

            var expiredSnapshots = new List<Snapshot>();
            var retainedSnapshots = new List<Snapshot>();

            foreach (var snap in completedSnapshots)
            {
                DateTime snapUtc = (snap.CompletedUtc ?? snap.StartedUtc).ToUniversalTime();
                if ((utcNowNormalized - snapUtc).TotalDays > retentionDays)
                {
                    expiredSnapshots.Add(snap);
                }
                else
                {
                    retainedSnapshots.Add(snap);
                }
            }

            // Never delete every completed recovery point even if all snapshots are older than RetentionDays.
            if (retainedSnapshots.Count == 0 && expiredSnapshots.Count > 0)
            {
                var newest = expiredSnapshots[^1];
                expiredSnapshots.RemoveAt(expiredSnapshots.Count - 1);
                retainedSnapshots.Add(newest);
                log?.Invoke("WARN", $"All completed snapshots exceeded {retentionDays} days; keeping newest snapshot ({newest.SnapshotDate:yyyy-MM-dd HH:mm:ss}) as minimum recovery point.");
            }

            result.RetainedSnapshotCount = retainedSnapshots.Count;
            result.ExpiredSnapshotCount = expiredSnapshots.Count;

            if (expiredSnapshots.Count == 0 || retainedSnapshots.Count == 0)
            {
                return result;
            }

            var targetSnap = retainedSnapshots[0];
            string targetSnapFolderName = $"Snapshot_{targetSnap.SnapshotDate:yyyy-MM-dd_HHmmss}";
            _fs.CreateDirectory(Path.Combine(backupRoot, targetSnapFolderName));

            foreach (var oldSnap in expiredSnapshots)
            {
                ct.ThrowIfCancellationRequested();
                onStatus?.Invoke($"Consolidating expired snapshot {oldSnap.SnapshotDate:yyyy-MM-dd HH:mm:ss}...");
                log?.Invoke("INFO", $"Consolidating expired snapshot: {oldSnap.SnapshotDate:yyyy-MM-dd HH:mm:ss}");

                var candidateFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    $"Snapshot_{oldSnap.SnapshotDate:yyyy-MM-dd_HHmmss}"
                };
                var oldFilesToDeleteAfterPromote = new List<(string OldFullPath, string OldRelativePath)>();
                bool snapFailed = false;

                var fileIdsWithNewerVersion = catalog.GetFileIdsWithCompletedVersionsBetween(oldSnap.Id, targetSnap.Id);
                var versions = catalog.GetFileVersionsForSnapshot(oldSnap.Id);
                foreach (var v in versions)
                {
                    ct.ThrowIfCancellationRequested();
                    if (v.ChangeType == ChangeType.Deleted || string.IsNullOrEmpty(v.BackupPath))
                        continue;

                    int firstSlash = FindFirstSlashIndex(v.BackupPath);
                    if (firstSlash > 0)
                    {
                        candidateFolders.Add(v.BackupPath[..firstSlash]);
                    }

                    bool neededByRetained = !v.IsCorrupted && !fileIdsWithNewerVersion.Contains(v.FileId);
                    if (!neededByRetained)
                    {
                        continue;
                    }

                    if (firstSlash <= 0 || firstSlash >= v.BackupPath.Length - 1)
                    {
                        string msg = $"Invalid BackupPath '{v.BackupPath}' for version {v.Id} during retention promotion; keeping snapshot {oldSnap.Id} intact.";
                        result.Failures.Add(msg);
                        log?.Invoke("ERROR", msg);
                        snapFailed = true;
                        break;
                    }

                    string relativeSubPath = v.BackupPath[(firstSlash + 1)..];
                    string oldFull = Path.Combine(backupRoot, v.BackupPath);
                    string newRelative = Path.Combine(targetSnapFolderName, relativeSubPath);
                    string newFull = Path.Combine(backupRoot, newRelative);

                    if (!string.Equals(oldFull, newFull, StringComparison.OrdinalIgnoreCase))
                    {
                        if (!_fs.FileExists(oldFull))
                        {
                            // Idempotent recovery: if a previous crash moved/staged the file to newFull before updating catalog
                            if (_fs.FileExists(newFull) && VerifyFileIntegrity(newFull, v.Size, v.Hash, ct))
                            {
                                catalog.UpdateVersionLocation(v.Id, targetSnap.Id, newRelative);
                                result.PromotedVersionsCount++;
                                continue;
                            }

                            string missingMsg = $"Missing sole physical backup copy '{oldFull}' for version {v.Id}; aborting pruning of snapshot {oldSnap.Id}.";
                            result.Failures.Add(missingMsg);
                            log?.Invoke("ERROR", missingMsg);
                            snapFailed = true;
                            break;
                        }

                        string stagedPath = newFull + ".promote.tmp";
                        try
                        {
                            PromoteFileStaged(oldFull, stagedPath, newFull, v.Size, v.Hash, ct);
                        }
                        catch (OperationCanceledException)
                        {
                            TryDeleteFile(stagedPath);
                            throw;
                        }
                        catch (Exception ex)
                        {
                            TryDeleteFile(stagedPath);
                            string failMsg = $"Promotion failed for '{v.BackupPath}' -> '{newRelative}': {ex.Message}. Snapshot {oldSnap.Id} preserved intact.";
                            result.Failures.Add(failMsg);
                            log?.Invoke("ERROR", failMsg);
                            snapFailed = true;
                            break;
                        }
                    }

                    try
                    {
                        catalog.UpdateVersionLocation(v.Id, targetSnap.Id, newRelative);
                        if (!string.Equals(oldFull, newFull, StringComparison.OrdinalIgnoreCase))
                        {
                            oldFilesToDeleteAfterPromote.Add((oldFull, v.BackupPath));
                        }
                        result.PromotedVersionsCount++;
                    }
                    catch (Exception ex)
                    {
                        string dbMsg = $"Catalog update failed for promoted version {v.Id} ('{newRelative}'): {ex.Message}. Snapshot {oldSnap.Id} preserved intact.";
                        result.Failures.Add(dbMsg);
                        log?.Invoke("ERROR", dbMsg);
                        snapFailed = true;
                        break;
                    }
                }

                // Data safety gate: NEVER delete an expired snapshot or its files/folders if any promotion step failed.
                if (snapFailed)
                {
                    continue;
                }

                try
                {
                    catalog.DeleteSnapshot(oldSnap.Id);
                }
                catch (Exception ex)
                {
                    string delSnapMsg = $"Failed deleting catalog metadata for expired snapshot {oldSnap.Id}: {ex.Message}";
                    result.Failures.Add(delSnapMsg);
                    log?.Invoke("ERROR", delSnapMsg);
                    continue;
                }

                var referencedBackupPaths = new HashSet<string>(catalog.GetAllReferencedBackupPaths(), StringComparer.OrdinalIgnoreCase);

                foreach (var (oldFull, oldRel) in oldFilesToDeleteAfterPromote)
                {
                    if (referencedBackupPaths.Contains(oldRel) || !_fs.FileExists(oldFull))
                        continue;

                    try
                    {
                        long fileBytes = _fs.GetFileMetadata(oldFull).Length;
                        _fs.DeleteFile(oldFull);
                        result.ReclaimedBytes += fileBytes;
                    }
                    catch (Exception ex)
                    {
                        string delFileMsg = $"Promoted copy is safe, but could not remove old file '{oldFull}': {ex.Message}";
                        result.Failures.Add(delFileMsg);
                        log?.Invoke("WARN", delFileMsg);
                    }
                }

                foreach (var folderName in candidateFolders)
                {
                    if (string.Equals(folderName, targetSnapFolderName, StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (catalog.IsFolderReferencedByAnySnapshot(folderName))
                        continue;

                    string dirPath = Path.Combine(backupRoot, folderName);
                    if (!_fs.DirectoryExists(dirPath))
                        continue;

                    try
                    {
                        long dirBytes = MeasureDirectoryBytes(dirPath);
                        _fs.DeleteDirectory(dirPath, recursive: true);
                        result.ReclaimedBytes += dirBytes;
                    }
                    catch (Exception ex)
                    {
                        string dirMsg = $"Could not remove expired snapshot folder '{dirPath}': {ex.Message}";
                        result.Failures.Add(dirMsg);
                        log?.Invoke("WARN", dirMsg);
                    }
                }

                result.PrunedSnapshotCount++;
            }

            return result;
        }

        public int CleanupFailedSnapshots(BackupCatalog catalog, string backupRoot, Action<string, string>? log = null)
        {
            int cleanedCount = 0;
            try
            {
                var failedSnapshots = catalog.GetFailedSnapshots(includeRunning: true);
                foreach (var failed in failedSnapshots)
                {
                    var candidateFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                    {
                        $"Snapshot_{failed.SnapshotDate:yyyy-MM-dd_HHmmss}"
                    };

                    var versions = catalog.GetFileVersionsForSnapshot(failed.Id);
                    foreach (var v in versions)
                    {
                        if (string.IsNullOrEmpty(v.BackupPath)) continue;
                        int firstSlash = FindFirstSlashIndex(v.BackupPath);
                        if (firstSlash > 0)
                        {
                            candidateFolders.Add(v.BackupPath[..firstSlash]);
                        }

                        string fullPath = Path.Combine(backupRoot, v.BackupPath);
                        if (!catalog.IsBackupPathReferenced(v.BackupPath, excludedVersionId: v.Id) && _fs.FileExists(fullPath))
                        {
                            TryDeleteFile(fullPath);
                        }
                    }

                    // Remove only folders not referenced by any other or completed snapshot
                    foreach (var folderName in candidateFolders)
                    {
                        if (catalog.IsFolderReferencedByOtherSnapshots(folderName, failed.Id)) continue;
                        if (catalog.IsFolderReferencedByCompletedSnapshots(folderName, failed.Id)) continue;

                        string dirPath = Path.Combine(backupRoot, folderName);
                        if (_fs.DirectoryExists(dirPath))
                        {
                            try { _fs.DeleteDirectory(dirPath, recursive: true); } catch { }
                        }
                    }

                    catalog.DeleteSnapshot(failed.Id);
                    cleanedCount++;
                }

                CleanupOrphanedTempFiles(catalog, backupRoot);

                if (cleanedCount > 0)
                {
                    log?.Invoke("INFO", $"Cleaned up {cleanedCount} incomplete/failed snapshot(s) to reclaim container space.");
                }
            }
            catch (Exception ex)
            {
                log?.Invoke("WARN", $"Failed-snapshot cleanup warning: {ex.Message}");
            }

            return cleanedCount;
        }

        private void CleanupOrphanedTempFiles(BackupCatalog catalog, string backupRoot)
        {
            try
            {
                if (!_fs.DirectoryExists(backupRoot)) return;
                var referenced = new HashSet<string>(catalog.GetAllReferencedBackupPaths(), StringComparer.OrdinalIgnoreCase);

                foreach (var snapDir in _fs.EnumerateDirectories(backupRoot))
                {
                    string folderName = Path.GetFileName(snapDir);
                    if (!folderName.StartsWith("Snapshot_", StringComparison.OrdinalIgnoreCase)) continue;
                    CleanupTempFilesRecursive(snapDir, backupRoot, referenced);
                }
            }
            catch { }
        }

        private void CleanupTempFilesRecursive(string dir, string backupRoot, HashSet<string> referenced)
        {
            try
            {
                foreach (var file in _fs.EnumerateFiles(dir))
                {
                    if (!file.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) &&
                        !file.EndsWith(".promote.tmp", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    string rel = Path.GetRelativePath(backupRoot, file);
                    if (!referenced.Contains(rel))
                    {
                        TryDeleteFile(file);
                    }
                }

                foreach (var sub in _fs.EnumerateDirectories(dir))
                {
                    CleanupTempFilesRecursive(sub, backupRoot, referenced);
                }
            }
            catch { }
        }

        private void PromoteFileStaged(
            string oldFull,
            string stagedPath,
            string newFull,
            long expectedSize,
            string? expectedHash,
            CancellationToken ct)
        {
            string? parent = Path.GetDirectoryName(newFull);
            if (!string.IsNullOrEmpty(parent) && !_fs.DirectoryExists(parent))
            {
                _fs.CreateDirectory(parent);
            }

            var oldMeta = _fs.GetFileMetadata(oldFull);
            long totalRead = 0;
            string actualHash;

            using (var sourceStream = _fs.OpenRead(oldFull))
            using (var destStream = _fs.CreateWrite(stagedPath))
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
                actualHash = BitConverter.ToString(sha256.Hash!).Replace("-", "").ToLowerInvariant();
            }

            if (!_fs.FileExists(stagedPath))
            {
                throw new IOException("Staged promotion file missing after copy.");
            }

            if (expectedSize >= 0 && totalRead != expectedSize)
            {
                throw new InvalidDataException($"Promoted file size mismatch (expected {expectedSize}, got {totalRead}).");
            }

            if (!string.IsNullOrWhiteSpace(expectedHash) &&
                !string.Equals(actualHash, expectedHash, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"Promoted file SHA-256 mismatch (expected {expectedHash}, got {actualHash}).");
            }

            _fs.MoveFile(stagedPath, newFull, overwrite: true);
            _fs.SetLastWriteTimeUtc(newFull, oldMeta.LastWriteUtc.ToUniversalTime());
        }

        private bool VerifyFileIntegrity(string path, long expectedSize, string? expectedHash, CancellationToken ct)
        {
            try
            {
                var meta = _fs.GetFileMetadata(path);
                if (expectedSize >= 0 && meta.Length != expectedSize)
                    return false;

                if (string.IsNullOrWhiteSpace(expectedHash))
                    return true;

                using var stream = _fs.OpenRead(path);
                using var sha256 = SHA256.Create();
                byte[] buffer = new byte[81920];
                int bytesRead;
                while ((bytesRead = stream.Read(buffer, 0, buffer.Length)) > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    sha256.TransformBlock(buffer, 0, bytesRead, buffer, 0);
                }
                sha256.TransformFinalBlock(buffer, 0, 0);
                string actualHash = BitConverter.ToString(sha256.Hash!).Replace("-", "").ToLowerInvariant();
                return string.Equals(actualHash, expectedHash, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        private long MeasureDirectoryBytes(string dir)
        {
            long total = 0;
            try
            {
                foreach (var f in _fs.EnumerateFiles(dir))
                {
                    try { total += _fs.GetFileMetadata(f).Length; } catch { }
                }
                foreach (var sub in _fs.EnumerateDirectories(dir))
                {
                    total += MeasureDirectoryBytes(sub);
                }
            }
            catch { }
            return total;
        }

        private void TryDeleteFile(string path)
        {
            try { if (_fs.FileExists(path)) _fs.DeleteFile(path); } catch { }
        }

        private static int FindFirstSlashIndex(string path)
        {
            int idx = path.IndexOf(Path.DirectorySeparatorChar);
            if (idx == -1) idx = path.IndexOf('/');
            return idx;
        }
    }
}
