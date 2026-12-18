using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using xBackup.Models;
using Xunit;

namespace xBackup.Tests
{
    public sealed class LocalBackupEngineTests
    {
        private static LocalBackupOptions CreateOptions(TempWorkspace ws, DateTime utcNow, params string[] roots) => new()
        {
            BackupRootDirectory = ws.BackupRoot,
            SourceRoots = roots,
            IsPathIncluded = _ => true,
            IsExactPathIncluded = p => roots.Any(r => p.StartsWith(r.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)),
            HasIncludedChildren = _ => false,
            IsPathExcluded = (_, _) => false,
            ApplyDefaultExclusions = false,
            MinimumFreeSpaceBytes = 0,
            RunRetentionAfterBackup = false,
            UtcNowProvider = () => utcNow,
            LocalNowProvider = () => utcNow
        };

        [Fact]
        public void InitialFull_UnchangedIncremental_Modified_New_And_DeletedFiles()
        {
            using var ws = new TempWorkspace();
            var t0 = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
            var f1 = ws.WriteSourceFile(ws.SourceA, "alpha.txt", "hello v1", t0);
            var f2 = ws.WriteSourceFile(ws.SourceA, @"sub\beta.txt", "beta v1", t0);

            using var catalog = new BackupCatalog(ws.CatalogPath, openRetries: 1, retryDelayMs: 0);
            var engine = new LocalBackupEngine();

            // 1. Initial full backup
            var r1 = engine.RunSnapshot(catalog, CreateOptions(ws, t0, ws.SourceA), CancellationToken.None);
            Assert.True(r1.Completed);
            Assert.Equal(2, r1.BackedUpCount);
            Assert.Equal(0, r1.UpToDateCount);

            // 2. Unchanged incremental run -> 0 copies
            var t1 = t0.AddHours(1);
            var r2 = engine.RunSnapshot(catalog, CreateOptions(ws, t1, ws.SourceA), CancellationToken.None);
            Assert.True(r2.Completed);
            Assert.Equal(0, r2.BackedUpCount);
            Assert.Equal(2, r2.UpToDateCount);

            // 3. Modified f1, new f3, deleted f2
            var t2 = t0.AddHours(2);
            ws.WriteSourceFile(ws.SourceA, "alpha.txt", "hello v2 updated", t2);
            var f3 = ws.WriteSourceFile(ws.SourceA, "gamma.txt", "gamma new", t2);
            File.Delete(f2);

            var r3 = engine.RunSnapshot(catalog, CreateOptions(ws, t2, ws.SourceA), CancellationToken.None);
            Assert.True(r3.Completed);
            Assert.Equal(2, r3.BackedUpCount);
            Assert.Equal(0, r3.UpToDateCount);
            Assert.Equal(1, r3.DeletedCount);

            // Verify point-in-time snapshot contents
            var snap1Files = catalog.GetFilesAtSnapshot(r1.SnapshotId);
            Assert.Equal(2, snap1Files.Count);
            var snap3Files = catalog.GetFilesAtSnapshot(r3.SnapshotId);
            Assert.Equal(2, snap3Files.Count);
            Assert.Contains(snap3Files, x => x.file.SourcePath == f1 && x.version.Hash == TempWorkspace.Sha256OfText("hello v2 updated"));
            Assert.Contains(snap3Files, x => x.file.SourcePath == f3);
            Assert.DoesNotContain(snap3Files, x => x.file.SourcePath == f2);
        }

        [Fact]
        public void ExcludedPaths_AreSkippedAndNotBackedUp()
        {
            using var ws = new TempWorkspace();
            var t0 = new DateTime(2026, 1, 2, 12, 0, 0, DateTimeKind.Utc);
            var kept = ws.WriteSourceFile(ws.SourceA, "keep.txt", "keep", t0);
            var ignored = ws.WriteSourceFile(ws.SourceA, @"ignored\skip.txt", "skip", t0);

            var opts = CreateOptions(ws, t0, ws.SourceA);
            opts.IsPathExcluded = (p, _) => p.Contains("ignored", StringComparison.OrdinalIgnoreCase);

            using var catalog = new BackupCatalog(ws.CatalogPath, openRetries: 1, retryDelayMs: 0);
            var r = new LocalBackupEngine().RunSnapshot(catalog, opts, CancellationToken.None);

            Assert.True(r.Completed);
            Assert.Equal(1, r.BackedUpCount);
            var files = catalog.GetFilesAtSnapshot(r.SnapshotId);
            Assert.Single(files);
            Assert.Equal(kept, files[0].file.SourcePath);
            Assert.DoesNotContain(files, x => x.file.SourcePath == ignored);
        }

        [Fact]
        public void MissingSourceRoot_DoesNotMarkItsFilesDeleted_WhenAnotherRootSucceeds()
        {
            using var ws = new TempWorkspace();
            var t0 = new DateTime(2026, 1, 3, 12, 0, 0, DateTimeKind.Utc);
            var fileA = ws.WriteSourceFile(ws.SourceA, "a.txt", "from A", t0);
            var fileB = ws.WriteSourceFile(ws.SourceB, "b.txt", "from B", t0);

            using var catalog = new BackupCatalog(ws.CatalogPath, openRetries: 1, retryDelayMs: 0);
            var engine = new LocalBackupEngine();

            var r1 = engine.RunSnapshot(catalog, CreateOptions(ws, t0, ws.SourceA, ws.SourceB), CancellationToken.None);
            Assert.True(r1.Completed);
            Assert.Equal(2, r1.BackedUpCount);

            // Simulate SourceB drive temporarily disconnected/missing while SourceA is online
            string missingRoot = Path.Combine(ws.Root, "MissingDriveB");
            // Temporarily move SourceB away so SourceB path does not exist
            string parked = Path.Combine(ws.Root, "ParkedB");
            Directory.Move(ws.SourceB, parked);
            try
            {
                var r2 = engine.RunSnapshot(catalog, CreateOptions(ws, t0.AddHours(1), ws.SourceA, ws.SourceB), CancellationToken.None);
                Assert.True(r2.Completed);
                Assert.Contains(ws.SourceB + "\\", r2.InaccessibleRoots, StringComparer.OrdinalIgnoreCase);
                Assert.Equal(0, r2.DeletedCount);

                var filesAtR2 = catalog.GetFilesAtSnapshot(r2.SnapshotId);
                Assert.Contains(filesAtR2, x => x.file.SourcePath == fileA);
                Assert.Contains(filesAtR2, x => x.file.SourcePath == fileB);
            }
            finally
            {
                if (Directory.Exists(parked)) Directory.Move(parked, ws.SourceB);
            }
        }

        [Fact]
        public void LockedSourceFile_IsSkippedSafelyWithoutFailingSnapshot()
        {
            using var ws = new TempWorkspace();
            var t0 = new DateTime(2026, 1, 4, 12, 0, 0, DateTimeKind.Utc);
            var okFile = ws.WriteSourceFile(ws.SourceA, "ok.txt", "good", t0);
            var lockedFile = ws.WriteSourceFile(ws.SourceA, "locked.txt", "secret", t0);

            var fs = new InterceptingBackupFileSystem
            {
                OnOpenRead = path =>
                {
                    if (string.Equals(path, lockedFile, StringComparison.OrdinalIgnoreCase))
                        throw new IOException("The process cannot access the file because it is being used by another process.");
                    return DefaultBackupFileSystem.Instance.OpenRead(path);
                }
            };

            using var catalog = new BackupCatalog(ws.CatalogPath, openRetries: 1, retryDelayMs: 0);
            var r = new LocalBackupEngine(fs).RunSnapshot(catalog, CreateOptions(ws, t0, ws.SourceA), CancellationToken.None);

            Assert.True(r.Completed);
            Assert.Equal(1, r.BackedUpCount);
            Assert.Equal(1, r.LockedOrSkippedCount);
            Assert.Single(catalog.GetFilesAtSnapshot(r.SnapshotId));
            Assert.Equal(okFile, catalog.GetFilesAtSnapshot(r.SnapshotId)[0].file.SourcePath);
        }

        [Fact]
        public void InterruptedAndAbandonedSnapshot_CleanedUpSafelyWithoutTouchingCompletedSnapshot()
        {
            using var ws = new TempWorkspace();
            var t0 = new DateTime(2026, 1, 5, 12, 0, 0, DateTimeKind.Utc);
            var f1 = ws.WriteSourceFile(ws.SourceA, "keep.txt", "v1", t0);

            using var catalog = new BackupCatalog(ws.CatalogPath, openRetries: 1, retryDelayMs: 0);
            var engine = new LocalBackupEngine();

            // Completed snapshot 1
            var r1 = engine.RunSnapshot(catalog, CreateOptions(ws, t0, ws.SourceA), CancellationToken.None);
            Assert.True(r1.Completed);

            // Simulate interrupted snapshot 2 (abandoned Running + orphaned .tmp file)
            var t1 = t0.AddHours(1);
            var abandoned = catalog.CreateSnapshot(t1, t1);
            string abandonedFolder = $"Snapshot_{t1:yyyy-MM-dd_HHmmss}";
            string abandonedDir = Path.Combine(ws.BackupRoot, abandonedFolder);
            Directory.CreateDirectory(abandonedDir);
            File.WriteAllText(Path.Combine(abandonedDir, "partial.txt.tmp"), "incomplete");

            // Also place an orphan .tmp inside completed snapshot 1 folder
            string snap1Dir = Path.Combine(ws.BackupRoot, r1.SnapshotFolderName);
            string orphanTmp = Path.Combine(snap1Dir, "orphan.tmp");
            File.WriteAllText(orphanTmp, "junk");

            // Modify f1 and run snapshot 3
            var t2 = t0.AddHours(2);
            ws.WriteSourceFile(ws.SourceA, "keep.txt", "v2", t2);
            var r3 = engine.RunSnapshot(catalog, CreateOptions(ws, t2, ws.SourceA), CancellationToken.None);

            Assert.True(r3.Completed);
            Assert.False(Directory.Exists(abandonedDir));
            Assert.False(File.Exists(orphanTmp));
            Assert.True(Directory.Exists(snap1Dir));

            // Completed snapshot 1 remains fully restorable
            var snap1 = catalog.GetFilesAtSnapshot(r1.SnapshotId);
            Assert.Single(snap1);
            Assert.True(File.Exists(Path.Combine(ws.BackupRoot, snap1[0].version.BackupPath!)));
        }

        [Fact]
        public void SameSizeSameTimestampChange_SkippedInFastMode_DetectedInVerifySourceHashMode()
        {
            using var ws = new TempWorkspace();
            var fixedMtime = new DateTime(2026, 1, 6, 12, 0, 0, DateTimeKind.Utc);
            var f1 = ws.WriteSourceFile(ws.SourceA, "stealth.txt", "AAAA", fixedMtime);

            using var catalog = new BackupCatalog(ws.CatalogPath, openRetries: 1, retryDelayMs: 0);
            var engine = new LocalBackupEngine();

            var r1 = engine.RunSnapshot(catalog, CreateOptions(ws, fixedMtime, ws.SourceA), CancellationToken.None);
            Assert.Equal(1, r1.BackedUpCount);

            // Rewrite with exact same length (4 bytes) and exact same LastWriteTimeUtc
            ws.WriteSourceFile(ws.SourceA, "stealth.txt", "BBBB", fixedMtime);

            // FastMetadata skips it
            var fastOpts = CreateOptions(ws, fixedMtime.AddHours(1), ws.SourceA);
            fastOpts.ChangeDetectionMode = LocalChangeDetectionMode.FastMetadata;
            var rFast = engine.RunSnapshot(catalog, fastOpts, CancellationToken.None);
            Assert.Equal(0, rFast.BackedUpCount);
            Assert.Equal(1, rFast.UpToDateCount);

            // VerifySourceHash catches the content change
            var strictOpts = CreateOptions(ws, fixedMtime.AddHours(2), ws.SourceA);
            strictOpts.ChangeDetectionMode = LocalChangeDetectionMode.VerifySourceHash;
            var rStrict = engine.RunSnapshot(catalog, strictOpts, CancellationToken.None);
            Assert.Equal(1, rStrict.BackedUpCount);

            var latest = catalog.GetFilesAtSnapshot(rStrict.SnapshotId);
            Assert.Single(latest);
            Assert.Equal(TempWorkspace.Sha256OfText("BBBB"), latest[0].version.Hash);
        }

        [Fact]
        public void MidCopyMutation_RetriesAndRejectsPersistentlyMutatingFileWithoutRecordingCorruptVersion()
        {
            using var ws = new TempWorkspace();
            var t0 = new DateTime(2026, 1, 7, 12, 0, 0, DateTimeKind.Utc);
            var mutatingFile = ws.WriteSourceFile(ws.SourceA, "live.log", "initial", t0);

            int metaCalls = 0;
            var fs = new InterceptingBackupFileSystem
            {
                OnGetFileMetadata = path =>
                {
                    if (string.Equals(path, mutatingFile, StringComparison.OrdinalIgnoreCase))
                    {
                        metaCalls++;
                        // Return a steadily advancing LastWriteUtc on every metadata read so before/after differ
                        return (7, t0.AddSeconds(metaCalls));
                    }
                    return DefaultBackupFileSystem.Instance.GetFileMetadata(path);
                }
            };

            var opts = CreateOptions(ws, t0, ws.SourceA);
            opts.MaxMidCopyRetries = 1;

            using var catalog = new BackupCatalog(ws.CatalogPath, openRetries: 1, retryDelayMs: 0);
            var r = new LocalBackupEngine(fs).RunSnapshot(catalog, opts, CancellationToken.None);

            Assert.True(r.Completed);
            Assert.Equal(0, r.BackedUpCount);
            Assert.Equal(1, r.LockedOrSkippedCount);
            Assert.Empty(catalog.GetFilesAtSnapshot(r.SnapshotId));

            // No .tmp file left behind
            string snapDir = Path.Combine(ws.BackupRoot, r.SnapshotFolderName);
            Assert.Empty(Directory.GetFiles(snapDir, "*.tmp", SearchOption.AllDirectories));
        }

        [Fact]
        public void CheckpointResume_AfterCancellation_CompletesRemainingFiles()
        {
            using var ws = new TempWorkspace();
            var t0 = new DateTime(2026, 1, 8, 12, 0, 0, DateTimeKind.Utc);
            var f1 = ws.WriteSourceFile(ws.SourceA, "one.txt", "111", t0);
            var f2 = ws.WriteSourceFile(ws.SourceA, "two.txt", "222", t0);

            using var catalog = new BackupCatalog(ws.CatalogPath, openRetries: 1, retryDelayMs: 0);
            using var cts = new CancellationTokenSource();

            int resumedIdx = -1;
            List<string>? resumedFiles = null;
            long bu = 0, utd = 0, lck = 0, bytes = 0;

            var fs = new InterceptingBackupFileSystem
            {
                OnMoveFile = (src, dst, ow) =>
                {
                    DefaultBackupFileSystem.Instance.MoveFile(src, dst, ow);
                    // Cancel right after first file finishes moving? Wait: cancel before second file starts in loop!
                    cts.Cancel();
                }
            };

            Assert.Throws<OperationCanceledException>(() =>
                new LocalBackupEngine(fs).RunSnapshot(
                    catalog,
                    CreateOptions(ws, t0, ws.SourceA),
                    cts.Token,
                    onBeforeCancellationThrow: (idx, files, b, u, l, by) =>
                    {
                        resumedIdx = idx;
                        resumedFiles = files;
                        bu = b;
                        utd = u;
                        lck = l;
                        bytes = by;
                    }));

            Assert.Equal(1, resumedIdx);
            Assert.NotNull(resumedFiles);

            // Resume from checkpoint without cancelling
            var resumeOpts = CreateOptions(ws, t0.AddMinutes(5), ws.SourceA);
            resumeOpts.ResumedFilesToProcess = resumedFiles;
            resumeOpts.ResumedStartIndex = resumedIdx;
            resumeOpts.InitialBackedUpCount = bu;
            resumeOpts.InitialUpToDateCount = utd;
            resumeOpts.InitialLockedCount = lck;
            resumeOpts.InitialBytesCopied = bytes;

            var r2 = new LocalBackupEngine().RunSnapshot(catalog, resumeOpts, CancellationToken.None);
            Assert.True(r2.Completed);
            Assert.Equal(2, r2.BackedUpCount);

            var latest = catalog.GetLatestFiles();
            Assert.Equal(2, latest.Count);
            Assert.Contains(latest, x => x.file.SourcePath == f1);
            Assert.Contains(latest, x => x.file.SourcePath == f2);
        }

        [Fact]
        public void LowSpace_AbortsBeforeCreatingSnapshot()
        {
            using var ws = new TempWorkspace();
            var t0 = new DateTime(2026, 1, 9, 12, 0, 0, DateTimeKind.Utc);
            ws.WriteSourceFile(ws.SourceA, "file.txt", "data", t0);

            var fs = new InterceptingBackupFileSystem
            {
                OnGetAvailableFreeSpace = _ => 100
            };

            var opts = CreateOptions(ws, t0, ws.SourceA);
            opts.MinimumFreeSpaceBytes = 1024;

            using var catalog = new BackupCatalog(ws.CatalogPath, openRetries: 1, retryDelayMs: 0);
            var r = new LocalBackupEngine(fs).RunSnapshot(catalog, opts, CancellationToken.None);

            Assert.True(r.AbortedLowSpace);
            Assert.False(r.Completed);
            Assert.Empty(catalog.GetCompletedSnapshots());
        }

        [Fact]
        public void EnsureVhdxExists_RefusesToFormatExistingFile()
        {
            using var ws = new TempWorkspace();
            string existingVhdx = Path.Combine(ws.BackupRoot, "Existing.vhdx");
            File.WriteAllText(existingVhdx, "existing-backup-data");

            Assert.Throws<InvalidOperationException>(() => VhdxManager.EnsureVhdxExists(existingVhdx, 20, "Z"));
            Assert.Equal("existing-backup-data", File.ReadAllText(existingVhdx));
        }

        [Fact]
        public void PostCopyStages_ProvideStatusOverrideAndCompleteQuickly()
        {
            using var ws = new TempWorkspace();
            var t0 = new DateTime(2026, 1, 10, 12, 0, 0, DateTimeKind.Utc);
            var f1 = ws.WriteSourceFile(ws.SourceA, "sample.txt", "content", t0);

            using var catalog = new BackupCatalog(ws.CatalogPath, openRetries: 1, retryDelayMs: 0);
            var engine = new LocalBackupEngine();

            var statusOverrides = new List<string>();
            var opts = CreateOptions(ws, t0, ws.SourceA);
            opts.RunRetentionAfterBackup = true;
            opts.RetentionDays = 30;

            var result = engine.RunSnapshot(
                catalog,
                opts,
                CancellationToken.None,
                onProgress: p =>
                {
                    if (!string.IsNullOrEmpty(p.StatusOverride))
                    {
                        statusOverrides.Add(p.StatusOverride);
                    }
                });

            Assert.True(result.Completed);
            Assert.Contains("Checking for deleted files...", statusOverrides);
            Assert.Contains("Finalizing snapshot catalog...", statusOverrides);
            Assert.Contains("Running retention engine (consolidating expired snapshots)...", statusOverrides);
        }
    }
}
