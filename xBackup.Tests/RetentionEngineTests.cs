using System;
using System.IO;
using System.Linq;
using System.Threading;
using xBackup.Models;
using Xunit;

namespace xBackup.Tests
{
    public sealed class RetentionEngineTests
    {
        private static LocalBackupOptions CreateOptions(TempWorkspace ws, DateTime utcNow, int retentionDays = 30, bool runRetention = false) => new()
        {
            BackupRootDirectory = ws.BackupRoot,
            SourceRoots = [ws.SourceA],
            IsPathIncluded = _ => true,
            IsExactPathIncluded = p => p.StartsWith(ws.SourceA.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase),
            HasIncludedChildren = _ => false,
            IsPathExcluded = (_, _) => false,
            ApplyDefaultExclusions = false,
            MinimumFreeSpaceBytes = 0,
            RetentionDays = retentionDays,
            RunRetentionAfterBackup = runRetention,
            UtcNowProvider = () => utcNow,
            LocalNowProvider = () => utcNow
        };

        [Fact]
        public void Retention_PromotesSoleUnchangedVersion_AndPreservesRestorabilityAcrossCycles()
        {
            using var ws = new TempWorkspace();
            var day0 = new DateTime(2026, 1, 1, 23, 55, 0, DateTimeKind.Utc);

            // unchanged.txt only copied in Snap 1 (day0)
            // interval.txt modified on day 20 and day 45
            // deleted.txt created day 0 and deleted day 20
            var unchanged = ws.WriteSourceFile(ws.SourceA, "unchanged.txt", "unchanged-content-v1", day0);
            var interval = ws.WriteSourceFile(ws.SourceA, "interval.txt", "interval-v1", day0);
            var deleted = ws.WriteSourceFile(ws.SourceA, "deleted.txt", "temp-v1", day0);

            using var catalog = new BackupCatalog(ws.CatalogPath, openRetries: 1, retryDelayMs: 0);
            var backupEngine = new LocalBackupEngine();

            // Snap 1: day 0
            var s1 = backupEngine.RunSnapshot(catalog, CreateOptions(ws, day0), CancellationToken.None);

            // Snap 2: day 20 (modify interval, delete deleted.txt)
            var day20 = day0.AddDays(20);
            ws.WriteSourceFile(ws.SourceA, "interval.txt", "interval-v2", day20);
            File.Delete(deleted);
            var s2 = backupEngine.RunSnapshot(catalog, CreateOptions(ws, day20), CancellationToken.None);

            // Snap 3: day 45 (retention = 30 days -> Snap 1 expired, Snap 2 & Snap 3 retained)
            var day45 = day0.AddDays(45);
            ws.WriteSourceFile(ws.SourceA, "interval.txt", "interval-v3", day45);
            var s3 = backupEngine.RunSnapshot(catalog, CreateOptions(ws, day45), CancellationToken.None);

            var retention = new RetentionEngine().RunRetention(catalog, ws.BackupRoot, retentionDays: 30, day45, CancellationToken.None);
            Assert.True(retention.Succeeded);
            Assert.Equal(2, retention.RetainedSnapshotCount);
            Assert.Equal(1, retention.ExpiredSnapshotCount);
            Assert.Equal(1, retention.PrunedSnapshotCount);
            Assert.Equal(1, retention.PromotedVersionsCount); // unchanged.txt promoted from s1 -> s2
            Assert.False(Directory.Exists(Path.Combine(ws.BackupRoot, s1.SnapshotFolderName)));

            // Snap 4: day 55 (retention = 30 days -> Snap 2 now expired, Snap 3 & Snap 4 retained)
            var day55 = day0.AddDays(55);
            var s4 = backupEngine.RunSnapshot(catalog, CreateOptions(ws, day55), CancellationToken.None);
            var retention2 = new RetentionEngine().RunRetention(catalog, ws.BackupRoot, retentionDays: 30, day55, CancellationToken.None);
            Assert.True(retention2.Succeeded);
            Assert.Equal(1, retention2.PrunedSnapshotCount);

            // Verify oldest retained (s3) and newest retained (s4) restore with exact SHA-256 hashes
            var restoreEngine = new RestoreEngine(catalog, ws.BackupRoot);
            foreach (var (snapId, expectedIntervalText, restoreSubDir) in new[]
            {
                (s3.SnapshotId, "interval-v3", "oldest"),
                (s4.SnapshotId, "interval-v3", "newest")
            })
            {
                string destDir = Path.Combine(ws.RestoreRoot, restoreSubDir);
                var files = catalog.GetFilesAtSnapshot(snapId)
                    .Select(x => (x.file.SourcePath, x.version))
                    .ToList();

                var errors = new System.Collections.Generic.List<string>();
                restoreEngine.RestoreFiles(files, destDir, fullRestore: false, overwrite: true, CancellationToken.None, (_, _, _) => { }, err => errors.Add(err));
                Assert.Empty(errors);

                string restoredUnchanged = Path.Combine(destDir, RestoreRelative(unchanged));
                string restoredInterval = Path.Combine(destDir, RestoreRelative(interval));
                Assert.Equal(TempWorkspace.Sha256OfText("unchanged-content-v1"), TempWorkspace.Sha256OfFile(restoredUnchanged));
                Assert.Equal(TempWorkspace.Sha256OfText(expectedIntervalText), TempWorkspace.Sha256OfFile(restoredInterval));
            }
        }

        [Fact]
        public void Retention_UtcBoundary_ExactNDaysRetained_PlusOneSecondExpired()
        {
            using var ws = new TempWorkspace();
            // Midnight UTC transition test
            var tSnap1 = new DateTime(2026, 1, 1, 23, 59, 59, DateTimeKind.Utc);
            ws.WriteSourceFile(ws.SourceA, "boundary.txt", "data", tSnap1);

            using var catalog = new BackupCatalog(ws.CatalogPath, openRetries: 1, retryDelayMs: 0);
            var backupEngine = new LocalBackupEngine();
            var s1 = backupEngine.RunSnapshot(catalog, CreateOptions(ws, tSnap1), CancellationToken.None);

            var tSnap2 = tSnap1.AddDays(30); // Exact 30 days later
            var s2 = backupEngine.RunSnapshot(catalog, CreateOptions(ws, tSnap2), CancellationToken.None);

            // At exact N days (TotalDays == 30.0): NOT expired
            var atExact = new RetentionEngine().RunRetention(catalog, ws.BackupRoot, retentionDays: 30, tSnap2, CancellationToken.None);
            Assert.Equal(0, atExact.ExpiredSnapshotCount);
            Assert.Equal(2, atExact.RetainedSnapshotCount);

            // At N days + 1 second: expired
            var afterOneSec = new RetentionEngine().RunRetention(catalog, ws.BackupRoot, retentionDays: 30, tSnap2.AddSeconds(1), CancellationToken.None);
            Assert.Equal(1, afterOneSec.ExpiredSnapshotCount);
            Assert.Equal(1, afterOneSec.PrunedSnapshotCount);
            Assert.Equal(1, afterOneSec.RetainedSnapshotCount);
            Assert.DoesNotContain(catalog.GetCompletedSnapshots(), s => s.Id == s1.SnapshotId);
            Assert.Contains(catalog.GetCompletedSnapshots(), s => s.Id == s2.SnapshotId);
        }

        [Fact]
        public void Retention_PromotionIoFailure_PreservesSoleCopyAndExpiredSnapshot()
        {
            using var ws = new TempWorkspace();
            var t0 = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
            var soleFile = ws.WriteSourceFile(ws.SourceA, "sole.txt", "critical-data", t0);

            using var catalog = new BackupCatalog(ws.CatalogPath, openRetries: 1, retryDelayMs: 0);
            var backupEngine = new LocalBackupEngine();
            var s1 = backupEngine.RunSnapshot(catalog, CreateOptions(ws, t0), CancellationToken.None);
            var s2 = backupEngine.RunSnapshot(catalog, CreateOptions(ws, t0.AddDays(40)), CancellationToken.None);

            var failingFs = new InterceptingBackupFileSystem
            {
                OnCreateWrite = path =>
                {
                    if (path.EndsWith(".promote.tmp", StringComparison.OrdinalIgnoreCase))
                        throw new IOException("Simulated disk full during promotion.");
                    return DefaultBackupFileSystem.Instance.CreateWrite(path);
                }
            };

            var res = new RetentionEngine(failingFs).RunRetention(catalog, ws.BackupRoot, 30, t0.AddDays(40), CancellationToken.None);
            Assert.False(res.Succeeded);
            Assert.Equal(0, res.PrunedSnapshotCount);

            // Expired snapshot and sole physical copy MUST remain intact and restorable!
            Assert.Contains(catalog.GetCompletedSnapshots(), s => s.Id == s1.SnapshotId);
            var s2Files = catalog.GetFilesAtSnapshot(s2.SnapshotId);
            Assert.Single(s2Files);
            string physical = Path.Combine(ws.BackupRoot, s2Files[0].version.BackupPath!);
            Assert.True(File.Exists(physical));
            Assert.Equal(TempWorkspace.Sha256OfText("critical-data"), TempWorkspace.Sha256OfFile(physical));
        }

        [Fact]
        public void Retention_PromotionHashMismatch_AbortsAndPreservesExpiredSnapshot()
        {
            using var ws = new TempWorkspace();
            var t0 = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
            ws.WriteSourceFile(ws.SourceA, "sole.txt", "good-bytes", t0);

            using var catalog = new BackupCatalog(ws.CatalogPath, openRetries: 1, retryDelayMs: 0);
            var backupEngine = new LocalBackupEngine();
            var s1 = backupEngine.RunSnapshot(catalog, CreateOptions(ws, t0), CancellationToken.None);
            var s2 = backupEngine.RunSnapshot(catalog, CreateOptions(ws, t0.AddDays(40)), CancellationToken.None);

            // Corrupt the physical source copy right before retention promotion
            var v1 = catalog.GetFileVersionsForSnapshot(s1.SnapshotId).Single();
            string oldFull = Path.Combine(ws.BackupRoot, v1.BackupPath!);
            File.WriteAllText(oldFull, "bit-rot!!");

            var res = new RetentionEngine().RunRetention(catalog, ws.BackupRoot, 30, t0.AddDays(40), CancellationToken.None);
            Assert.False(res.Succeeded);
            Assert.Equal(0, res.PrunedSnapshotCount);
            Assert.Contains(catalog.GetCompletedSnapshots(), s => s.Id == s1.SnapshotId);
            Assert.True(File.Exists(oldFull));
            Assert.Empty(Directory.GetFiles(ws.BackupRoot, "*.promote.tmp", SearchOption.AllDirectories));
        }

        [Fact]
        public void Retention_FolderDeleteFailure_PromotedCopyRemainsSafeAndRestorable()
        {
            using var ws = new TempWorkspace();
            var t0 = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
            ws.WriteSourceFile(ws.SourceA, "sole.txt", "precious", t0);

            using var catalog = new BackupCatalog(ws.CatalogPath, openRetries: 1, retryDelayMs: 0);
            var backupEngine = new LocalBackupEngine();
            var s1 = backupEngine.RunSnapshot(catalog, CreateOptions(ws, t0), CancellationToken.None);
            var s2 = backupEngine.RunSnapshot(catalog, CreateOptions(ws, t0.AddDays(40)), CancellationToken.None);

            var fs = new InterceptingBackupFileSystem
            {
                OnDeleteDirectory = (path, _) => throw new IOException("Directory locked by Explorer.")
            };

            var res = new RetentionEngine(fs).RunRetention(catalog, ws.BackupRoot, 30, t0.AddDays(40), CancellationToken.None);
            Assert.False(res.Succeeded); // Reports folder delete failure
            Assert.Equal(1, res.PromotedVersionsCount);

            // Retained snapshot s2 points to promoted copy inside s2 folder and restores cleanly
            var s2Files = catalog.GetFilesAtSnapshot(s2.SnapshotId);
            Assert.Single(s2Files);
            Assert.StartsWith(s2.SnapshotFolderName, s2Files[0].version.BackupPath!);
            string promotedPhysical = Path.Combine(ws.BackupRoot, s2Files[0].version.BackupPath!);
            Assert.True(File.Exists(promotedPhysical));
            Assert.Equal(TempWorkspace.Sha256OfText("precious"), TempWorkspace.Sha256OfFile(promotedPhysical));
        }

        [Fact]
        public void Retention_CancellationMidRun_LeavesRemainingDataIntact()
        {
            using var ws = new TempWorkspace();
            var t0 = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
            ws.WriteSourceFile(ws.SourceA, "a.txt", "aaa", t0);
            ws.WriteSourceFile(ws.SourceA, "b.txt", "bbb", t0);

            using var catalog = new BackupCatalog(ws.CatalogPath, openRetries: 1, retryDelayMs: 0);
            var backupEngine = new LocalBackupEngine();
            var s1 = backupEngine.RunSnapshot(catalog, CreateOptions(ws, t0), CancellationToken.None);
            var s2 = backupEngine.RunSnapshot(catalog, CreateOptions(ws, t0.AddDays(40)), CancellationToken.None);

            using var cts = new CancellationTokenSource();
            var fs = new InterceptingBackupFileSystem
            {
                OnMoveFile = (src, dst, ow) =>
                {
                    DefaultBackupFileSystem.Instance.MoveFile(src, dst, ow);
                    // Cancel after first file finishes moving, before snapshot deletion
                    cts.Cancel();
                }
            };

            Assert.Throws<OperationCanceledException>(() =>
                new RetentionEngine(fs).RunRetention(catalog, ws.BackupRoot, 30, t0.AddDays(40), cts.Token));

            // s1 is still intact in catalog and both versions remain restorable (even after a subsequent recovery run!)
            Assert.Contains(catalog.GetCompletedSnapshots(), s => s.Id == s1.SnapshotId);

            // Re-run retention cleanly (tests idempotent recovery when first file was already moved before catalog update)
            var recovery = new RetentionEngine().RunRetention(catalog, ws.BackupRoot, 30, t0.AddDays(40), CancellationToken.None);
            Assert.True(recovery.Succeeded);
            Assert.Equal(1, recovery.PrunedSnapshotCount);
            Assert.Equal(2, catalog.GetFilesAtSnapshot(s2.SnapshotId).Count);
        }

        [Fact]
        public void Retention_CatalogUpdateFailure_PreservesExpiredSnapshotAndSoleCopy()
        {
            using var ws = new TempWorkspace();
            var t0 = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
            var sole = ws.WriteSourceFile(ws.SourceA, "sole.txt", "db-safety-bytes", t0);

            using var catalog = new BackupCatalog(ws.CatalogPath, openRetries: 1, retryDelayMs: 0);
            var backupEngine = new LocalBackupEngine();
            var s1 = backupEngine.RunSnapshot(catalog, CreateOptions(ws, t0), CancellationToken.None);
            var day40 = t0.AddDays(40);
            var s2 = backupEngine.RunSnapshot(catalog, CreateOptions(ws, day40), CancellationToken.None);

            // Inject a deterministic SQLite trigger failure on FileVersions UPDATE
            using (var rawConn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={ws.CatalogPath};Pooling=False"))
            {
                rawConn.Open();
                using var cmd = rawConn.CreateCommand();
                cmd.CommandText = "CREATE TRIGGER fail_fv_update BEFORE UPDATE ON FileVersions BEGIN SELECT RAISE(ABORT, 'Simulated catalog update failure'); END;";
                cmd.ExecuteNonQuery();
            }

            var res = new RetentionEngine().RunRetention(catalog, ws.BackupRoot, 30, day40, CancellationToken.None);
            Assert.False(res.Succeeded);
            Assert.Equal(0, res.PrunedSnapshotCount);
            Assert.Contains(catalog.GetCompletedSnapshots(), s => s.Id == s1.SnapshotId);

            // Original version in s1 must remain intact
            var v1 = catalog.GetFileVersionsForSnapshot(s1.SnapshotId).Single();
            string s1Physical = Path.Combine(ws.BackupRoot, v1.BackupPath!);
            Assert.True(File.Exists(s1Physical));
            Assert.Equal(TempWorkspace.Sha256OfText("db-safety-bytes"), TempWorkspace.Sha256OfFile(s1Physical));

            // Remove trigger and verify next retention run recovers cleanly and preserves restorability
            using (var rawConn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={ws.CatalogPath};Pooling=False"))
            {
                rawConn.Open();
                using var cmd = rawConn.CreateCommand();
                cmd.CommandText = "DROP TRIGGER fail_fv_update;";
                cmd.ExecuteNonQuery();
            }

            var retry = new RetentionEngine().RunRetention(catalog, ws.BackupRoot, 30, day40, CancellationToken.None);
            Assert.True(retry.Succeeded);
            Assert.Equal(1, retry.PrunedSnapshotCount);

            var errors = new System.Collections.Generic.List<string>();
            var filesAtS2 = catalog.GetFilesAtSnapshot(s2.SnapshotId).Select(x => (x.file.SourcePath, x.version)).ToList();
            new RestoreEngine(catalog, ws.BackupRoot).RestoreFiles(filesAtS2, ws.RestoreRoot, fullRestore: false, overwrite: true, CancellationToken.None, (_, _, _) => { }, err => errors.Add(err));
            Assert.Empty(errors);
            string restoredPath = Path.Combine(ws.RestoreRoot, RestoreRelative(sole));
            Assert.Equal(TempWorkspace.Sha256OfText("db-safety-bytes"), TempWorkspace.Sha256OfFile(restoredPath));
        }

        private static string RestoreRelative(string sourcePath)
        {
            char drive = char.ToUpperInvariant(sourcePath[0]);
            return Path.Combine(drive.ToString(), sourcePath[3..]);
        }
    }
}
