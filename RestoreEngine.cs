using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using xBackup.Models;

namespace xBackup
{
    public class RestoreEngine
    {
        private readonly BackupCatalog _catalog;
        private readonly string _backupRoot;

        public RestoreEngine(BackupCatalog catalog, string backupRoot)
        {
            _catalog = catalog;
            _backupRoot = string.IsNullOrEmpty(backupRoot) || backupRoot.EndsWith(Path.DirectorySeparatorChar)
                ? backupRoot
                : backupRoot + Path.DirectorySeparatorChar;
        }

        public void RestoreFiles(List<(string sourcePath, FileVersion version)> filesToRestore, string? targetPath, bool fullRestore, bool overwrite, CancellationToken token, Action<string, int, int> onProgress, Action<string>? onError = null)
        {
            int count = 0;
            int total = filesToRestore.Count;

            foreach (var item in filesToRestore)
            {
                token.ThrowIfCancellationRequested();
                count++;
                onProgress?.Invoke(item.sourcePath, count, total);

                if (string.IsNullOrEmpty(item.version.BackupPath)) continue;

                string physicalSourcePath = Path.Combine(_backupRoot, item.version.BackupPath);
                if (!File.Exists(physicalSourcePath))
                {
                    onError?.Invoke($"Missing physical backup file: {item.version.BackupPath}");
                    continue;
                }

                string destinationPath;
                if (fullRestore)
                {
                    destinationPath = item.sourcePath;
                }
                else
                {
                    string relativePath = GetRelativePathForRestore(item.sourcePath);
                    destinationPath = Path.Combine(targetPath ?? string.Empty, relativePath);
                }

                if (File.Exists(destinationPath) && !overwrite) continue;

                string tempDest = destinationPath + ".xbrestore.tmp";
                try
                {
                    string? parent = Path.GetDirectoryName(destinationPath);
                    if (!string.IsNullOrEmpty(parent) && !Directory.Exists(parent))
                    {
                        Directory.CreateDirectory(parent);
                    }

                    string actualHash;
                    long totalRead = 0;
                    using (var sourceStream = new FileStream(physicalSourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.SequentialScan))
                    using (var destStream = new FileStream(tempDest, FileMode.Create, FileAccess.Write, FileShare.None))
                    using (var sha256 = SHA256.Create())
                    {
                        byte[] buffer = new byte[81920];
                        int bytesRead;
                        while ((bytesRead = sourceStream.Read(buffer, 0, buffer.Length)) > 0)
                        {
                            token.ThrowIfCancellationRequested();
                            sha256.TransformBlock(buffer, 0, bytesRead, buffer, 0);
                            destStream.Write(buffer, 0, bytesRead);
                            totalRead += bytesRead;
                        }
                        sha256.TransformFinalBlock(buffer, 0, 0);
                        actualHash = BitConverter.ToString(sha256.Hash!).Replace("-", "").ToLowerInvariant();
                    }

                    if (item.version.Size >= 0 && totalRead != item.version.Size)
                    {
                        try { if (File.Exists(tempDest)) File.Delete(tempDest); } catch { }
                        onError?.Invoke($"Integrity check failed (size mismatch: expected {item.version.Size}, got {totalRead}) for {item.sourcePath} ({item.version.BackupPath})");
                        continue;
                    }

                    if (!string.IsNullOrWhiteSpace(item.version.Hash) &&
                        !string.Equals(actualHash, item.version.Hash, StringComparison.OrdinalIgnoreCase))
                    {
                        try { if (File.Exists(tempDest)) File.Delete(tempDest); } catch { }
                        onError?.Invoke($"Integrity check failed (SHA-256 mismatch) for {item.sourcePath} ({item.version.BackupPath})");
                        continue;
                    }

                    File.Move(tempDest, destinationPath, overwrite: true);
                    File.SetLastWriteTimeUtc(destinationPath, item.version.LastWriteUtc);
                }
                catch (OperationCanceledException)
                {
                    try { if (File.Exists(tempDest)) File.Delete(tempDest); } catch { }
                    throw;
                }
                catch (Exception ex)
                {
                    try { if (File.Exists(tempDest)) File.Delete(tempDest); } catch { }
                    onError?.Invoke($"Failed to restore {item.sourcePath}: {ex.Message}");
                }
            }
        }

        private string GetRelativePathForRestore(string sourcePath)
        {
            if (sourcePath.Length >= 3 && sourcePath[1] == ':' && sourcePath[2] == '\\')
            {
                char driveLetter = char.ToUpper(sourcePath[0]);
                return Path.Combine(driveLetter.ToString(), sourcePath.Substring(3));
            }
            return sourcePath;
        }
    }
}
