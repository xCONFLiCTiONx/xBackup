using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Xunit;

namespace xBackup.Tests
{
    public sealed class RestoreEngineTests
    {
        [Fact]
        public void RestoreFiles_VerifiesSha256AndPreservesLastWriteTime()
        {
            using var ws = new TempWorkspace();
            var mtime = new DateTime(2026, 2, 10, 8, 30, 0, DateTimeKind.Utc);
            var srcFile = ws.WriteSourceFile(ws.SourceA, @"docs\report.txt", "verified-payload", mtime);

            using var catalog = new BackupCatalog(ws.CatalogPath, openRetries: 1, retryDelayMs: 0);
            var opts = new LocalBackupOptions
            {
                BackupRootDirectory = ws.BackupRoot,
                SourceRoots = [ws.SourceA],
                IsPathIncluded = _ => true,
                IsExactPathIncluded = p => p.StartsWith(ws.SourceA.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase),
                HasIncludedChildren = _ => false,
                IsPathExcluded = (_, _) => false,
                ApplyDefaultExclusions = false,
                MinimumFreeSpaceBytes = 0,
                RunRetentionAfterBackup = false,
                UtcNowProvider = () => mtime,
                LocalNowProvider = () => mtime
            };
            var snap = new LocalBackupEngine().RunSnapshot(catalog, opts, CancellationToken.None);
            var items = catalog.GetFilesAtSnapshot(snap.SnapshotId).Select(x => (x.file.SourcePath, x.version)).ToList();

            var errors = new List<string>();
            new RestoreEngine(catalog, ws.BackupRoot).RestoreFiles(
                items, ws.RestoreRoot, fullRestore: false, overwrite: true, CancellationToken.None, (_, _, _) => { }, err => errors.Add(err));

            Assert.Empty(errors);
            string restored = Path.Combine(ws.RestoreRoot, char.ToUpperInvariant(srcFile[0]).ToString(), srcFile[3..]);
            Assert.True(File.Exists(restored));
            Assert.Equal("verified-payload", File.ReadAllText(restored));
            Assert.Equal(mtime.Ticks, File.GetLastWriteTimeUtc(restored).Ticks);
        }

        [Fact]
        public void RestoreFiles_CorruptedBackupFile_FailsWithoutOverwritingExistingDestination()
        {
            using var ws = new TempWorkspace();
            var t0 = new DateTime(2026, 2, 11, 9, 0, 0, DateTimeKind.Utc);
            var srcFile = ws.WriteSourceFile(ws.SourceA, "important.txt", "clean-original", t0);

            using var catalog = new BackupCatalog(ws.CatalogPath, openRetries: 1, retryDelayMs: 0);
            var opts = new LocalBackupOptions
            {
                BackupRootDirectory = ws.BackupRoot,
                SourceRoots = [ws.SourceA],
                IsPathIncluded = _ => true,
                IsExactPathIncluded = p => p.StartsWith(ws.SourceA.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase),
                HasIncludedChildren = _ => false,
                IsPathExcluded = (_, _) => false,
                ApplyDefaultExclusions = false,
                MinimumFreeSpaceBytes = 0,
                RunRetentionAfterBackup = false,
                UtcNowProvider = () => t0,
                LocalNowProvider = () => t0
            };
            var snap = new LocalBackupEngine().RunSnapshot(catalog, opts, CancellationToken.None);
            var items = catalog.GetFilesAtSnapshot(snap.SnapshotId).Select(x => (x.file.SourcePath, x.version)).ToList();

            // Corrupt the physical backup copy with same byte length to verify SHA-256 detection
            string backupCopy = Path.Combine(ws.BackupRoot, items[0].version.BackupPath!);
            File.WriteAllText(backupCopy, "corrupted-byte");

            // Pre-existing good file at restore target should NOT be clobbered
            string destPath = Path.Combine(ws.RestoreRoot, char.ToUpperInvariant(srcFile[0]).ToString(), srcFile[3..]);
            Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
            File.WriteAllText(destPath, "existing-safe-file");

            var errors = new List<string>();
            new RestoreEngine(catalog, ws.BackupRoot).RestoreFiles(
                items, ws.RestoreRoot, fullRestore: false, overwrite: true, CancellationToken.None, (_, _, _) => { }, err => errors.Add(err));

            Assert.Single(errors);
            Assert.Contains("SHA-256", errors[0], StringComparison.OrdinalIgnoreCase);
            Assert.Equal("existing-safe-file", File.ReadAllText(destPath));
            Assert.Empty(Directory.GetFiles(ws.RestoreRoot, "*.xbrestore.tmp", SearchOption.AllDirectories));
        }
    }
}
