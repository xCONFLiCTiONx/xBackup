using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace xBackup
{
    public static class GlobalExclusions
    {
        private static readonly object _lock = new object();
        public static HashSet<string> CustomExcludedPaths { get; } = new HashSet<string>();
        public static HashSet<string> SelectedDrives { get; } = new HashSet<string>();
        public static HashSet<string> IncludedPaths { get; } = new HashSet<string>();
        private static readonly HashSet<string> _includedAncestors = new HashSet<string>();

        // Drive-root-only OS/system folders (matched ONLY at depth 1, e.g. C:\Windows, never E:\proj\scripts\windows)
        private static readonly HashSet<string> _excludedRootFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "$recycle.bin", "system volume information", "windows", "program files",
            "program files (x86)", "recovery", "config.msi", "perflogs", "documents and settings"
        };

        // Pre-optimized sets for fast lookup (matched against directory segments only, never filenames)
        private static readonly HashSet<string> _excludedFolderNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "node_modules", ".vs", ".idea", "target", "bin", "obj", "build",
            "inetcache", "webcache", "dxcache", "d3dscache", "crashrpt", "_cache", "cache", "cache2",
            "cacheddata", "code cache", "gpucache", "assetcache"
        };

        private static readonly string[] _excludedPathSegments = new[]
        {
            @"\appdata\locallow",
            @"\appdata\local\packages",
            @"\programdata\packages",
            @"\programdata\microsoft\windows defender",
            @"\programdata\microsoft\crypto",
            @"\application data",
            @"\appdata\local\google\androidstudio",
            @"\appdata\local\temp",
            @"\appdata\local\microsoft\edge\user data",
            @"\google\chrome\user data\default\cache",
            @"\mozilla\firefox\profiles\",
            @"\appdata\roaming\discord\cache",
            @"\appdata\roaming\spotify\storage",
            @"\microsoft\windows\inetcache",
            @"\programdata\package cache",
            @"\windows\temp",
            @"\microsoft.yourphone",
            @"\mobiledeviceconnect",
            @"\phone-link",
            @"\crossdevice",
            @"\$recycle.bin",
            @"\system volume information"
        };

        public static int RetentionDays { get; set; } = 90;

        private static string GetConfigFilePath(string fileName)
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string folder = Path.Combine(appData, "SmartBackupEngine");
            if (!Directory.Exists(folder)) Directory.CreateDirectory(folder);
            return Path.Combine(folder, fileName);
        }

        public static string NormalizePath(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return string.Empty;
            string p = path.Trim().ToLowerInvariant().Replace('/', '\\');
            if (p.Length > 3)
            {
                p = p.TrimEnd('\\');
            }
            else if (p.Length == 2 && p[1] == ':')
            {
                p += "\\";
            }
            return p;
        }

        private static void RebuildIncludedAncestorsLocked()
        {
            _includedAncestors.Clear();
            foreach (var path in IncludedPaths)
            {
                try
                {
                    string? parent = Path.GetDirectoryName(path);
                    while (!string.IsNullOrEmpty(parent))
                    {
                        string normParent = NormalizePath(parent);
                        if (!_includedAncestors.Add(normParent)) break;
                        parent = Path.GetDirectoryName(normParent);
                    }
                }
                catch { }
            }
        }

        private static bool HasNonDefaultCustomExcludedChildrenLocked(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            string prefix = NormalizePath(path);
            if (!prefix.EndsWith("\\")) prefix += "\\";

            foreach (var p in CustomExcludedPaths)
            {
                if (p.StartsWith(prefix, StringComparison.Ordinal) &&
                    !IsDefaultExcluded(p, isDirectory: true) &&
                    !IsDefaultExcluded(p, isDirectory: false))
                {
                    return true;
                }
            }
            return false;
        }

        private static void MigrateDirectoryLocked(string dirPath)
        {
            string norm = NormalizePath(dirPath);
            if (string.IsNullOrEmpty(norm)) return;
            if (CustomExcludedPaths.Contains(norm) || IsDefaultExcluded(dirPath, isDirectory: true)) return;

            try
            {
                if (new DirectoryInfo(dirPath).Attributes.HasFlag(FileAttributes.ReparsePoint)) return;
            }
            catch { return; }

            // If no non-default custom exclusions exist under this folder, it is FULLY selected.
            if (!HasNonDefaultCustomExcludedChildrenLocked(dirPath))
            {
                IncludedPaths.Add(norm);
                return;
            }

            // Partially selected folder: include only currently non-excluded children so future
            // new items added directly inside this partial folder are NOT auto-included.
            try
            {
                foreach (var file in Directory.GetFiles(dirPath))
                {
                    try
                    {
                        var fi = new FileInfo(file);
                        if (fi.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                        if (fi.Attributes.HasFlag(FileAttributes.System)) continue;
                    }
                    catch { continue; }

                    string normFile = NormalizePath(file);
                    if (!CustomExcludedPaths.Contains(normFile) && !IsDefaultExcluded(file, isDirectory: false))
                    {
                        IncludedPaths.Add(normFile);
                    }
                }
            }
            catch { }

            try
            {
                foreach (var subDir in Directory.GetDirectories(dirPath))
                {
                    MigrateDirectoryLocked(subDir);
                }
            }
            catch { }
        }

        public static void Load()
        {
            bool shouldPersistMigrated = false;

            lock (_lock)
            {
                try
                {
                    // Load Exclusions
                    string exclusionPath = GetConfigFilePath("custom_exclusions.json");
                    bool hasLegacyConfig = File.Exists(exclusionPath);
                    if (hasLegacyConfig)
                    {
                        string json = File.ReadAllText(exclusionPath);
                        var list = JsonSerializer.Deserialize<List<string>>(json);
                        CustomExcludedPaths.Clear();
                        if (list != null)
                        {
                            foreach (var item in list)
                            {
                                string norm = NormalizePath(item);
                                if (!string.IsNullOrEmpty(norm))
                                {
                                    CustomExcludedPaths.Add(norm);
                                }
                            }
                        }
                    }

                    // Load Selected Drives
                    string drivesPath = GetConfigFilePath("selected_drives.json");
                    SelectedDrives.Clear();
                    if (File.Exists(drivesPath))
                    {
                        hasLegacyConfig = true;
                        string json = File.ReadAllText(drivesPath);
                        var list = JsonSerializer.Deserialize<List<string>>(json);
                        if (list != null)
                        {
                            foreach (var drive in list)
                            {
                                if (!string.IsNullOrWhiteSpace(drive))
                                    SelectedDrives.Add(drive.Trim().ToUpperInvariant());
                            }
                        }
                    }
                    else
                    {
                        // Default to C: if nothing saved
                        SelectedDrives.Add("C:\\");
                    }

                    // Load Smart Included Paths (fully selected roots/files)
                    string includedPath = GetConfigFilePath("included_paths.json");
                    IncludedPaths.Clear();
                    if (File.Exists(includedPath))
                    {
                        string json = File.ReadAllText(includedPath);
                        var list = JsonSerializer.Deserialize<List<string>>(json);
                        if (list != null)
                        {
                            foreach (var item in list)
                            {
                                string norm = NormalizePath(item);
                                if (!string.IsNullOrEmpty(norm))
                                {
                                    IncludedPaths.Add(norm);
                                }
                            }
                        }
                        RebuildIncludedAncestorsLocked();
                    }
                    else if (hasLegacyConfig)
                    {
                        // One-time smart migration from legacy exclusion-only config
                        foreach (var drive in SelectedDrives)
                        {
                            if (Directory.Exists(drive))
                            {
                                MigrateDirectoryLocked(drive);
                            }
                        }
                        RebuildIncludedAncestorsLocked();
                        shouldPersistMigrated = true;
                    }
                    else
                    {
                        // Fresh install defaults: C:\Users and C:\ProgramData fully selected
                        IncludedPaths.Add(@"c:\users");
                        IncludedPaths.Add(@"c:\programdata");
                        RebuildIncludedAncestorsLocked();
                    }

                    // Load Retention Days setting
                    string retentionPath = GetConfigFilePath("retention_settings.json");
                    if (File.Exists(retentionPath))
                    {
                        string json = File.ReadAllText(retentionPath);
                        var val = JsonSerializer.Deserialize<int>(json);
                        if (val > 0)
                        {
                            RetentionDays = val;
                        }
                    }
                }
                catch { }
            }

            if (shouldPersistMigrated)
            {
                Save();
            }
        }

        public static void UpdateSettings(IEnumerable<string> includedPaths, IEnumerable<string> exclusions, IEnumerable<string> drives, int retentionDays)
        {
            lock (_lock)
            {
                IncludedPaths.Clear();
                foreach (var path in includedPaths)
                {
                    string norm = NormalizePath(path);
                    if (!string.IsNullOrEmpty(norm))
                    {
                        IncludedPaths.Add(norm);
                    }
                }
                RebuildIncludedAncestorsLocked();

                CustomExcludedPaths.Clear();
                foreach (var path in exclusions)
                {
                    string norm = NormalizePath(path);
                    if (!string.IsNullOrEmpty(norm) && !IsDefaultExcluded(norm, isDirectory: true) && !IsDefaultExcluded(norm, isDirectory: false))
                    {
                        CustomExcludedPaths.Add(norm);
                    }
                }

                SelectedDrives.Clear();
                foreach (var drive in drives)
                {
                    if (!string.IsNullOrWhiteSpace(drive))
                        SelectedDrives.Add(drive.Trim().ToUpperInvariant());
                }

                if (retentionDays > 0)
                {
                    RetentionDays = retentionDays;
                }
            }
            Save();
        }

        public static void Save()
        {
            lock (_lock)
            {
                try
                {
                    // Save Smart Included Paths
                    string includedPath = GetConfigFilePath("included_paths.json");
                    var inclList = IncludedPaths.OrderBy(p => p, StringComparer.Ordinal).ToList();
                    string inclJson = JsonSerializer.Serialize(inclList, new JsonSerializerOptions { WriteIndented = true });
                    File.WriteAllText(includedPath, inclJson);

                    // Save Exclusions
                    string exclusionPath = GetConfigFilePath("custom_exclusions.json");
                    var exclList = CustomExcludedPaths.OrderBy(p => p, StringComparer.Ordinal).ToList();
                    string exclJson = JsonSerializer.Serialize(exclList, new JsonSerializerOptions { WriteIndented = true });
                    File.WriteAllText(exclusionPath, exclJson);

                    // Save Selected Drives
                    string drivesPath = GetConfigFilePath("selected_drives.json");
                    var driveList = SelectedDrives.OrderBy(p => p, StringComparer.Ordinal).ToList();
                    string driveJson = JsonSerializer.Serialize(driveList, new JsonSerializerOptions { WriteIndented = true });
                    File.WriteAllText(drivesPath, driveJson);

                    // Save Retention Days setting
                    string retentionPath = GetConfigFilePath("retention_settings.json");
                    string rentJson = JsonSerializer.Serialize(RetentionDays);
                    File.WriteAllText(retentionPath, rentJson);
                }
                catch { }
            }
        }

        public static bool IsExactPathIncluded(string path)
        {
            string norm = NormalizePath(path);
            if (string.IsNullOrEmpty(norm)) return false;
            lock (_lock)
            {
                return IncludedPaths.Contains(norm);
            }
        }

        public static bool IsPathIncluded(string path)
        {
            string norm = NormalizePath(path);
            if (string.IsNullOrEmpty(norm)) return false;

            lock (_lock)
            {
                if (IncludedPaths.Contains(norm)) return true;

                try
                {
                    string? parent = Path.GetDirectoryName(norm);
                    while (!string.IsNullOrEmpty(parent))
                    {
                        string normParent = NormalizePath(parent);
                        if (IncludedPaths.Contains(normParent)) return true;
                        parent = Path.GetDirectoryName(normParent);
                    }
                }
                catch { }
            }
            return false;
        }

        public static bool HasIncludedChildren(string path)
        {
            string norm = NormalizePath(path);
            if (string.IsNullOrEmpty(norm)) return false;

            lock (_lock)
            {
                return _includedAncestors.Contains(norm);
            }
        }

        public static List<string> GetIncludedPathsUnderPath(string path)
        {
            if (string.IsNullOrEmpty(path)) return new List<string>();
            string prefix = NormalizePath(path);
            if (!prefix.EndsWith("\\")) prefix += "\\";

            lock (_lock)
            {
                return IncludedPaths.Where(p => p.StartsWith(prefix, StringComparison.Ordinal)).ToList();
            }
        }

        public static bool IsCustomExcluded(string lowerPath)
        {
            string normalized = NormalizePath(lowerPath);
            if (string.IsNullOrEmpty(normalized)) return false;

            lock (_lock)
            {
                if (CustomExcludedPaths.Contains(normalized)) return true;

                try
                {
                    string? parent = Path.GetDirectoryName(normalized);
                    while (!string.IsNullOrEmpty(parent))
                    {
                        string normParent = NormalizePath(parent);
                        if (CustomExcludedPaths.Contains(normParent)) return true;
                        parent = Path.GetDirectoryName(normParent);
                    }
                }
                catch { }
            }

            return false;
        }

        public static bool HasCustomExcludedChildren(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            string prefix = NormalizePath(path);
            if (!prefix.EndsWith("\\")) prefix += "\\";

            lock (_lock)
            {
                return CustomExcludedPaths.Any(p => p.StartsWith(prefix, StringComparison.Ordinal));
            }
        }

        public static List<string> GetExclusionsUnderPath(string path)
        {
            if (string.IsNullOrEmpty(path)) return new List<string>();
            string prefix = NormalizePath(path);
            if (!prefix.EndsWith("\\")) prefix += "\\";

            lock (_lock)
            {
                return CustomExcludedPaths.Where(p => p.StartsWith(prefix, StringComparison.Ordinal)).ToList();
            }
        }

        public static bool IsDefaultExcluded(string fullPath, bool isDirectory = false)
        {
            if (string.IsNullOrEmpty(fullPath)) return false;
            string lower = fullPath.ToLowerInvariant().Replace('/', '\\').TrimEnd('\\');

            // 1. Check for specific system files at the end of the path
            if (!isDirectory && (lower.EndsWith("pagefile.sys") || lower.EndsWith("swapfile.sys") || lower.EndsWith("hiberfil.sys")))
                return true;

            // 2. Check directory segments only (never match folder rules against a file's own name)
            string[] segments = lower.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            int dirSegmentEnd = isDirectory ? segments.Length : segments.Length - 1;

            // 2a. Drive-root-only OS folders (e.g. C:\Windows, C:\Recovery, E:\$RECYCLE.BIN)
            if (dirSegmentEnd > 1 && segments[0].EndsWith(":") && _excludedRootFolders.Contains(segments[1]))
                return true;

            // 2b. Common build/cache directory names at any depth
            for (int i = 1; i < dirSegmentEnd; i++)
            {
                if (_excludedFolderNames.Contains(segments[i]))
                    return true;
            }

            // 3. Check for specific path patterns (ensure we match whole segments)
            foreach (var pattern in _excludedPathSegments)
            {
                int index = lower.IndexOf(pattern);
                if (index != -1)
                {
                    // Check if the match is at the end of the string or followed by a separator
                    int end = index + pattern.Length;
                    if (end == lower.Length || lower[end] == '\\' || lower[end] == '/')
                    {
                        return true;
                    }
                }
            }

            return false;
        }
    }
}