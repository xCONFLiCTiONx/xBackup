using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace xBackup.Tests
{
    internal sealed class TempWorkspace : IDisposable
    {
        public string Root { get; }
        public string SourceA { get; }
        public string SourceB { get; }
        public string BackupRoot { get; }
        public string RestoreRoot { get; }
        public string CatalogPath { get; }

        public TempWorkspace()
        {
            Root = Path.Combine(Path.GetTempPath(), "xBackupTests_" + Guid.NewGuid().ToString("N"));
            SourceA = Path.Combine(Root, "SourceA");
            SourceB = Path.Combine(Root, "SourceB");
            BackupRoot = Path.Combine(Root, "BackupRoot");
            RestoreRoot = Path.Combine(Root, "RestoreRoot");
            CatalogPath = Path.Combine(BackupRoot, "BackupCatalog.db");

            Directory.CreateDirectory(SourceA);
            Directory.CreateDirectory(SourceB);
            Directory.CreateDirectory(BackupRoot);
            Directory.CreateDirectory(RestoreRoot);
        }

        private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

        public string WriteSourceFile(string root, string relPath, string content, DateTime? lastWriteUtc = null)
        {
            string full = Path.Combine(root, relPath);
            string? dir = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(full, content, Utf8NoBom);
            if (lastWriteUtc.HasValue)
            {
                File.SetLastWriteTimeUtc(full, lastWriteUtc.Value);
            }
            return full;
        }

        public static string Sha256OfFile(string path)
        {
            using var fs = File.OpenRead(path);
            using var sha = SHA256.Create();
            return Convert.ToHexString(sha.ComputeHash(fs)).ToLowerInvariant();
        }

        public static string Sha256OfText(string text)
        {
            using var sha = SHA256.Create();
            return Convert.ToHexString(sha.ComputeHash(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
        }

        public void Dispose()
        {
            try
            {
                Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
                if (Directory.Exists(Root))
                {
                    Directory.Delete(Root, recursive: true);
                }
            }
            catch { }
        }
    }

    internal sealed class InterceptingBackupFileSystem : IBackupFileSystem
    {
        private readonly IBackupFileSystem _inner = DefaultBackupFileSystem.Instance;

        public Func<string, Stream>? OnOpenRead { get; set; }
        public Func<string, Stream>? OnCreateWrite { get; set; }
        public Action<string, string, bool>? OnMoveFile { get; set; }
        public Action<string, bool>? OnDeleteDirectory { get; set; }
        public Action<string>? OnDeleteFile { get; set; }
        public Func<string, (long Length, DateTime LastWriteUtc)>? OnGetFileMetadata { get; set; }
        public Func<string, long>? OnGetAvailableFreeSpace { get; set; }

        public bool FileExists(string path) => _inner.FileExists(path);
        public bool DirectoryExists(string path) => _inner.DirectoryExists(path);
        public void CreateDirectory(string path) => _inner.CreateDirectory(path);
        public void DeleteFile(string path)
        {
            if (OnDeleteFile != null) { OnDeleteFile(path); return; }
            _inner.DeleteFile(path);
        }
        public void DeleteDirectory(string path, bool recursive)
        {
            if (OnDeleteDirectory != null) { OnDeleteDirectory(path, recursive); return; }
            _inner.DeleteDirectory(path, recursive);
        }
        public void MoveFile(string source, string destination, bool overwrite)
        {
            if (OnMoveFile != null) { OnMoveFile(source, destination, overwrite); return; }
            _inner.MoveFile(source, destination, overwrite);
        }
        public Stream OpenRead(string path) => OnOpenRead != null ? OnOpenRead(path) : _inner.OpenRead(path);
        public Stream CreateWrite(string path) => OnCreateWrite != null ? OnCreateWrite(path) : _inner.CreateWrite(path);
        public (long Length, DateTime LastWriteUtc) GetFileMetadata(string path) => OnGetFileMetadata != null ? OnGetFileMetadata(path) : _inner.GetFileMetadata(path);
        public void SetLastWriteTimeUtc(string path, DateTime utc) => _inner.SetLastWriteTimeUtc(path, utc);
        public IEnumerable<string> EnumerateFiles(string path) => _inner.EnumerateFiles(path);
        public IEnumerable<string> EnumerateDirectories(string path) => _inner.EnumerateDirectories(path);
        public FileAttributes GetAttributes(string path) => _inner.GetAttributes(path);
        public long GetAvailableFreeSpace(string rootPath) => OnGetAvailableFreeSpace != null ? OnGetAvailableFreeSpace(rootPath) : _inner.GetAvailableFreeSpace(rootPath);
    }
}
