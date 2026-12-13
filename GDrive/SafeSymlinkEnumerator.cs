using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace xBackup.GDrive
{
    public sealed class EnumeratedLocalFile
    {
        public string FullPath { get; init; } = string.Empty;
        public string RelativePath { get; init; } = string.Empty;
        public long Size { get; init; }
        public DateTime LastWriteTimeUtc { get; init; }
        public bool ViaSymlink { get; init; }
    }

    public sealed class SymlinkWatchTarget
    {
        public string RealDirectoryPath { get; init; } = string.Empty;
        public string LogicalRootPath { get; init; } = string.Empty;
        public string LogicalSubPrefix { get; init; } = string.Empty;
        public GDriveFolderMapping Mapping { get; init; } = null!;

        public string TranslateToLogicalRelativePath(string fullEventPath)
        {
            string relFromReal = Path.GetRelativePath(RealDirectoryPath, fullEventPath).Replace('\\', '/');
            if (relFromReal == ".") relFromReal = string.Empty;
            if (string.IsNullOrEmpty(LogicalSubPrefix)) return relFromReal;
            return string.IsNullOrEmpty(relFromReal) ? LogicalSubPrefix : $"{LogicalSubPrefix}/{relFromReal}";
        }
    }

    /// <summary>
    /// Walks local folders while safely following directory junctions and file/folder symlinks
    /// with per-branch canonical path cycle detection.
    /// </summary>
    public static class SafeSymlinkEnumerator
    {
        public static List<EnumeratedLocalFile> EnumerateFiles(
            string rootDir,
            bool followSymlinks,
            Func<string, string, bool> isDirectoryExcluded,
            CancellationToken ct)
        {
            var results = new List<EnumeratedLocalFile>();
            if (string.IsNullOrWhiteSpace(rootDir) || !Directory.Exists(rootDir))
                return results;

            string rootCanonical = GetCanonicalDirectoryPath(rootDir);
            var activeBranch = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { rootCanonical };

            WalkDirectory(rootDir, string.Empty, viaSymlink: false, followSymlinks, isDirectoryExcluded, activeBranch, results, ct);
            return results;
        }

        private static void WalkDirectory(
            string dirPath,
            string relPrefix,
            bool viaSymlink,
            bool followSymlinks,
            Func<string, string, bool> isDirectoryExcluded,
            HashSet<string> activeBranch,
            List<EnumeratedLocalFile> results,
            CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();

            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(dirPath);
            }
            catch
            {
                return;
            }

            foreach (var filePath in files)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var fi = new FileInfo(filePath);
                    bool fileIsLink = fi.Attributes.HasFlag(FileAttributes.ReparsePoint);
                    if (fileIsLink && !followSymlinks)
                        continue;

                    long size = fi.Length;
                    DateTime mtime = fi.LastWriteTimeUtc;
                    bool fileViaLink = viaSymlink || fileIsLink;

                    if (fileIsLink)
                    {
                        var resolved = fi.ResolveLinkTarget(returnFinalTarget: true) as FileInfo;
                        if (resolved != null && resolved.Exists)
                        {
                            size = resolved.Length;
                            mtime = resolved.LastWriteTimeUtc;
                        }
                        else if (!fi.Exists)
                        {
                            continue; // Broken symlink
                        }
                    }

                    string fileName = Path.GetFileName(filePath);
                    string relPath = string.IsNullOrEmpty(relPrefix) ? fileName : $"{relPrefix}/{fileName}";

                    results.Add(new SymlinkResolvedHolder
                    {
                        FullPath = filePath,
                        RelativePath = relPath,
                        Size = size,
                        LastWriteTimeUtc = mtime,
                        ViaSymlink = fileViaLink
                    }.ToFile());
                }
                catch
                {
                    // Skip inaccessible / broken link
                }
            }

            IEnumerable<string> subDirs;
            try
            {
                subDirs = Directory.EnumerateDirectories(dirPath);
            }
            catch
            {
                return;
            }

            foreach (var subDir in subDirs)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var di = new DirectoryInfo(subDir);
                    bool isLink = di.Attributes.HasFlag(FileAttributes.ReparsePoint);
                    if (isLink && !followSymlinks)
                        continue;

                    string dirName = di.Name;
                    string nextRel = string.IsNullOrEmpty(relPrefix) ? dirName : $"{relPrefix}/{dirName}";
                    if (isDirectoryExcluded(dirName, nextRel))
                        continue;

                    string canonical = GetCanonicalDirectoryPath(subDir);
                    if (string.IsNullOrEmpty(canonical) || !Directory.Exists(canonical))
                        continue;

                    if (!activeBranch.Add(canonical))
                        continue; // Prevent circular junction loops

                    try
                    {
                        WalkDirectory(subDir, nextRel, viaSymlink || isLink, followSymlinks, isDirectoryExcluded, activeBranch, results, ct);
                    }
                    finally
                    {
                        activeBranch.Remove(canonical);
                    }
                }
                catch
                {
                    // Skip broken or inaccessible directory
                }
            }
        }

        public static List<SymlinkWatchTarget> DiscoverWatchTargets(
            GDriveFolderMapping mapping,
            Func<string, string, bool> isDirectoryExcluded)
        {
            var targets = new List<SymlinkWatchTarget>();
            if (string.IsNullOrWhiteSpace(mapping.LocalPath) || !Directory.Exists(mapping.LocalPath))
                return targets;

            string rootReal = GetCanonicalDirectoryPath(mapping.LocalPath);
            targets.Add(new SymlinkWatchTarget
            {
                RealDirectoryPath = Directory.Exists(rootReal) ? rootReal : mapping.LocalPath,
                LogicalRootPath = mapping.LocalPath,
                LogicalSubPrefix = string.Empty,
                Mapping = mapping
            });

            if (!mapping.FollowSymlinks)
                return targets;

            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { rootReal };
            DiscoverSymlinkTargetsRecursive(mapping.LocalPath, string.Empty, mapping, isDirectoryExcluded, visited, targets);
            return targets;
        }

        private static void DiscoverSymlinkTargetsRecursive(
            string dirPath,
            string relPrefix,
            GDriveFolderMapping mapping,
            Func<string, string, bool> isDirectoryExcluded,
            HashSet<string> visited,
            List<SymlinkWatchTarget> targets)
        {
            IEnumerable<string> subDirs;
            try { subDirs = Directory.EnumerateDirectories(dirPath); }
            catch { return; }

            foreach (var subDir in subDirs)
            {
                try
                {
                    var di = new DirectoryInfo(subDir);
                    string nextRel = string.IsNullOrEmpty(relPrefix) ? di.Name : $"{relPrefix}/{di.Name}";
                    if (isDirectoryExcluded(di.Name, nextRel)) continue;

                    bool isLink = di.Attributes.HasFlag(FileAttributes.ReparsePoint);
                    string canonical = GetCanonicalDirectoryPath(subDir);
                    if (string.IsNullOrEmpty(canonical) || !Directory.Exists(canonical)) continue;
                    if (!visited.Add(canonical)) continue;

                    if (isLink)
                    {
                        targets.Add(new SymlinkWatchTarget
                        {
                            RealDirectoryPath = canonical,
                            LogicalRootPath = mapping.LocalPath,
                            LogicalSubPrefix = nextRel,
                            Mapping = mapping
                        });
                    }

                    DiscoverSymlinkTargetsRecursive(subDir, nextRel, mapping, isDirectoryExcluded, visited, targets);
                }
                catch { }
            }
        }

        public static string GetCanonicalDirectoryPath(string dirPath)
        {
            try
            {
                var di = new DirectoryInfo(dirPath);
                if (di.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    var target = di.ResolveLinkTarget(returnFinalTarget: true);
                    if (target != null)
                        return Path.GetFullPath(target.FullName).TrimEnd('\\');
                }
                return Path.GetFullPath(dirPath).TrimEnd('\\');
            }
            catch
            {
                return dirPath.TrimEnd('\\');
            }
        }

        private readonly struct SymlinkResolvedHolder
        {
            public string FullPath { get; init; }
            public string RelativePath { get; init; }
            public long Size { get; init; }
            public DateTime LastWriteTimeUtc { get; init; }
            public bool ViaSymlink { get; init; }

            public EnumeratedLocalFile ToFile() => new()
            {
                FullPath = FullPath,
                RelativePath = RelativePath,
                Size = Size,
                LastWriteTimeUtc = LastWriteTimeUtc,
                ViaSymlink = ViaSymlink
            };
        }
    }
}
