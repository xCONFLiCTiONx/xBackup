using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace xBackup.GDrive
{
    public enum OffsiteTier
    {
        Mandatory,
        Recommended,
        NotRecommended
    }

    public sealed class OffsiteCandidateFolder : INotifyPropertyChanged
    {
        private bool _isSelected;
        private string _targetRemoteParentId = "root";
        private string _targetRemoteFolderName = string.Empty;
        private bool _syncDirectlyIntoParent;
        private string _suggestedRemotePath = string.Empty;

        public bool IsSelected
        {
            get => _isSelected;
            set => SetField(ref _isSelected, value);
        }

        public OffsiteTier Tier { get; set; }
        public string LocalPath { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;

        public string TargetRemoteParentId
        {
            get => _targetRemoteParentId;
            set => SetField(ref _targetRemoteParentId, value);
        }

        public string TargetRemoteFolderName
        {
            get => _targetRemoteFolderName;
            set => SetField(ref _targetRemoteFolderName, value);
        }

        public bool SyncDirectlyIntoParent
        {
            get => _syncDirectlyIntoParent;
            set => SetField(ref _syncDirectlyIntoParent, value);
        }

        public string SuggestedRemotePath
        {
            get => _suggestedRemotePath;
            set => SetField(ref _suggestedRemotePath, value);
        }

        public int UploadableFileCount { get; set; }
        public long UploadableBytes { get; set; }
        public int OversizedFileCount { get; set; }
        public long OversizedBytes { get; set; }
        public long LargestFileBytes { get; set; }
        public string Reason { get; set; } = string.Empty;
        public bool AlreadyMapped { get; set; }

        public string TierLabel => Tier switch
        {
            OffsiteTier.Mandatory => "MANDATORY",
            OffsiteTier.Recommended => "REVIEW",
            _ => "SKIP / LARGE"
        };

        public string SizeSummary
        {
            get
            {
                string baseStr = $"{UploadableFileCount:N0} files • {GDriveSyncEngine.FormatBytes(UploadableBytes)}";
                if (OversizedFileCount > 0)
                    baseStr += $" (+{OversizedFileCount:N0} > limit: {GDriveSyncEngine.FormatBytes(OversizedBytes)})";
                return baseStr;
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        private void SetField<T>(ref T field, T value, [CallerMemberName] string? prop = null)
        {
            if (EqualityComparer<T>.Default.Equals(field, value)) return;
            field = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
        }
    }

    /// <summary>
    /// One-time targeted drive scanner that identifies irreplaceable personal/work folders
    /// for Google Drive offsite backup while skipping Windows/OS/cache/game trees and large Wi-Fi hogs.
    /// </summary>
    public static class OffsiteRecommendationScanner
    {
        [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
        private static extern int StrCmpLogicalW(string psz1, string psz2);

        private static readonly HashSet<string> DriveRootSkips = new(StringComparer.OrdinalIgnoreCase)
        {
            "windows", "windows.old", "program files", "program files (x86)", "programdata",
            "$recycle.bin", "system volume information", "recovery", "perflogs", "msocache",
            "intel", "amd", "nvidia", "drivers", "temp", "config.msi", "documents and settings",
            "oneget", "boot", "efi"
        };

        private static readonly HashSet<string> SubfolderSkips = new(StringComparer.OrdinalIgnoreCase)
        {
            "node_modules", ".git", ".vs", ".idea", "bin", "obj", "packages", "target",
            "dist", "build", "__pycache__", ".venv", "venv", ".nuget", ".gradle", ".cargo",
            ".npm", ".cache", "cache", "cache2", "gpucache", "code cache", "crashdumps",
            "temp", "tmp", "steamlibrary", "steamapps", "epic games", "xboxgames",
            "riot games", "origin games", "ubisoft game launcher", "virtualbox vms",
            "vmware", "hyper-v", "wsl", "appdata"
        };

        private static readonly HashSet<string> MandatoryExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx", ".odt", ".ods", ".rtf", ".txt", ".md", ".csv",
            ".jpg", ".jpeg", ".png", ".heic", ".heif", ".raw", ".cr2", ".nef", ".arw", ".dng", ".tif", ".tiff",
            ".kdbx", ".pem", ".key", ".pfx", ".p12", ".ppk", ".ovpn", ".gpg", ".asc", ".jks", ".keystore",
            ".cs", ".py", ".ts", ".tsx", ".js", ".jsx", ".ps1", ".sql", ".xaml", ".go", ".rs", ".cpp", ".c", ".h",
            ".db", ".sqlite", ".sqlite3", ".json", ".yaml", ".yml"
        };

        private static readonly HashSet<string> HeavyOrRedownloadableExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".vhdx", ".vhd", ".vmdk", ".vdi", ".iso", ".img", ".wim", ".esd",
            ".mp4", ".mkv", ".avi", ".mov", ".wmv", ".m4v", ".flv",
            ".exe", ".msi", ".msix", ".cab", ".pak", ".bin"
        };

        private static readonly HashSet<string> MandatoryFolderKeywords = new(StringComparer.OrdinalIgnoreCase)
        {
            "personal", "documents", "pictures", "photos", "desktop", "vault", "keys", "certs",
            "tax", "taxes", "finance", "legal", "medical", "passwords", "xreponotes",
            ".ssh", ".gnupg", "projects", "source", "repos", "work", "notes", "obsidian"
        };

        private static readonly HashSet<string> StandardUserSubfolders = new(StringComparer.OrdinalIgnoreCase)
        {
            "personal", "documents", "pictures", "desktop", "music", "videos", "downloads",
            ".ssh", ".gnupg", ".aws", ".kube", "source", "projects", "repos"
        };

        private static readonly string[] HighValueAppDataRelativePaths =
        [
            @"Local\xRepoNotes\Backups",
            @"Roaming\Obsidian",
            @"Roaming\KeePass",
            @"Local\1Password",
            @"Roaming\Bitwarden",
            @"Roaming\Thunderbird\Profiles"
        ];

        public static List<OffsiteCandidateFolder> ScanSelectedDrives(
            IEnumerable<string> selectedDrives,
            int maxFileSizeMb,
            bool followSymlinks,
            IEnumerable<string> alreadyMappedPaths,
            IProgress<string>? progress,
            CancellationToken ct)
        {
            long maxBytes = maxFileSizeMb > 0 ? maxFileSizeMb * 1024L * 1024L : long.MaxValue;
            var mappedSet = new HashSet<string>(
                alreadyMappedPaths.Select(p => p.Trim().TrimEnd('\\')),
                StringComparer.OrdinalIgnoreCase);

            var candidatePaths = new List<(string Path, bool FromAppData)>();
            var seenDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var rawDrive in selectedDrives)
            {
                ct.ThrowIfCancellationRequested();
                string drive = rawDrive.Trim();
                if (!drive.EndsWith('\\')) drive += "\\";
                if (!Directory.Exists(drive)) continue;

                progress?.Report($"Discovering folders on {drive}...");

                IEnumerable<string> topDirs;
                try { topDirs = Directory.EnumerateDirectories(drive); }
                catch { continue; }

                foreach (var dir in topDirs)
                {
                    ct.ThrowIfCancellationRequested();
                    string name = Path.GetFileName(dir);
                    if (string.IsNullOrWhiteSpace(name) || DriveRootSkips.Contains(name))
                        continue;

                    if (string.Equals(name, "Users", StringComparison.OrdinalIgnoreCase))
                    {
                        CollectUserProfileCandidates(dir, candidatePaths, seenDirs);
                        continue;
                    }

                    if (seenDirs.Add(dir))
                        candidatePaths.Add((dir, false));
                }
            }

            var results = new List<OffsiteCandidateFolder>(candidatePaths.Count);
            for (int i = 0; i < candidatePaths.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var (path, fromAppData) = candidatePaths[i];
                progress?.Report($"Analyzing ({i + 1}/{candidatePaths.Count}): {path}");

                var candidate = AnalyzeCandidateFolder(path, fromAppData, maxBytes, followSymlinks, mappedSet, ct);
                if (candidate != null)
                    results.Add(candidate);
            }

            results.Sort((a, b) =>
            {
                int tierCmp = a.Tier.CompareTo(b.Tier);
                if (tierCmp != 0) return tierCmp;
                return StrCmpLogicalW(a.LocalPath, b.LocalPath);
            });

            return results;
        }

        private static void CollectUserProfileCandidates(
            string usersRoot,
            List<(string Path, bool FromAppData)> candidatePaths,
            HashSet<string> seenDirs)
        {
            IEnumerable<string> userDirs;
            try { userDirs = Directory.EnumerateDirectories(usersRoot); }
            catch { return; }

            foreach (var userDir in userDirs)
            {
                string userName = Path.GetFileName(userDir);
                if (userName.Equals("Public", StringComparison.OrdinalIgnoreCase) ||
                    userName.Equals("Default", StringComparison.OrdinalIgnoreCase) ||
                    userName.Equals("Default User", StringComparison.OrdinalIgnoreCase) ||
                    userName.Equals("All Users", StringComparison.OrdinalIgnoreCase))
                    continue;

                try
                {
                    foreach (var sub in Directory.EnumerateDirectories(userDir))
                    {
                        string subName = Path.GetFileName(sub);
                        if (subName.Equals("AppData", StringComparison.OrdinalIgnoreCase))
                            continue;

                        if (StandardUserSubfolders.Contains(subName) || !subName.StartsWith('.'))
                        {
                            if (seenDirs.Add(sub))
                                candidatePaths.Add((sub, false));
                        }
                    }
                }
                catch { }

                string appData = Path.Combine(userDir, "AppData");
                if (Directory.Exists(appData))
                {
                    foreach (var rel in HighValueAppDataRelativePaths)
                    {
                        string target = Path.Combine(appData, rel);
                        if (Directory.Exists(target) && seenDirs.Add(target))
                            candidatePaths.Add((target, true));
                    }
                }
            }
        }

        private static OffsiteCandidateFolder? AnalyzeCandidateFolder(
            string folderPath,
            bool fromAppData,
            long maxBytes,
            bool followSymlinks,
            HashSet<string> mappedSet,
            CancellationToken ct)
        {
            string folderName = Path.GetFileName(folderPath.TrimEnd('\\'));
            var files = SafeSymlinkEnumerator.EnumerateFiles(
                folderPath,
                followSymlinks,
                (dirName, _) => SubfolderSkips.Contains(dirName),
                ct);

            if (files.Count == 0)
                return null;

            int uploadableCount = 0;
            long uploadableBytes = 0;
            int oversizedCount = 0;
            long oversizedBytes = 0;
            long largestFile = 0;
            int irreplaceableHits = 0;
            int heavyHits = 0;
            bool hasVhdxContainer = false;

            foreach (var f in files)
            {
                if (f.Size > largestFile) largestFile = f.Size;
                string ext = Path.GetExtension(f.FullPath);

                if (ext.Equals(".vhdx", StringComparison.OrdinalIgnoreCase) || ext.Equals(".vhd", StringComparison.OrdinalIgnoreCase))
                    hasVhdxContainer = true;

                if (f.Size <= maxBytes)
                {
                    uploadableCount++;
                    uploadableBytes += f.Size;
                }
                else
                {
                    oversizedCount++;
                    oversizedBytes += f.Size;
                }

                if (MandatoryExtensions.Contains(ext))
                    irreplaceableHits++;
                else if (HeavyOrRedownloadableExtensions.Contains(ext))
                    heavyHits++;
            }

            bool keywordMatch = fromAppData || MandatoryFolderKeywords.Contains(folderName);
            bool isDownloadsOrMedia = folderName.Equals("Downloads", StringComparison.OrdinalIgnoreCase) ||
                                      folderName.Equals("Movies", StringComparison.OrdinalIgnoreCase) ||
                                      folderName.Equals("Videos", StringComparison.OrdinalIgnoreCase) ||
                                      folderName.Equals("Program Files", StringComparison.OrdinalIgnoreCase) ||
                                      folderName.Equals("Games", StringComparison.OrdinalIgnoreCase);

            OffsiteTier tier;
            string reason;

            if (hasVhdxContainer)
            {
                tier = OffsiteTier.NotRecommended;
                reason = "Contains local VHDX backup container(s) — already backed up locally and far too large for Wi-Fi.";
            }
            else if (uploadableCount == 0 && oversizedCount > 0)
            {
                tier = OffsiteTier.NotRecommended;
                reason = $"All {oversizedCount:N0} file(s) exceed the Wi-Fi max file size limit.";
            }
            else if (isDownloadsOrMedia && heavyHits >= irreplaceableHits)
            {
                tier = OffsiteTier.NotRecommended;
                reason = "Primarily re-downloadable installers, archives, or large media files.";
            }
            else if (keywordMatch && irreplaceableHits > 0 && uploadableBytes <= 25L * 1024 * 1024 * 1024)
            {
                tier = OffsiteTier.Mandatory;
                reason = fromAppData
                    ? $"Irreplaceable app data/notes ({irreplaceableHits:N0} documents/DBs)."
                    : $"Irreplaceable personal/key files ({irreplaceableHits:N0} docs/photos/keys) — safe for Wi-Fi ({GDriveSyncEngine.FormatBytes(uploadableBytes)}).";
            }
            else if (irreplaceableHits >= 3 && uploadableBytes <= 50L * 1024 * 1024 * 1024)
            {
                tier = OffsiteTier.Recommended;
                reason = $"Contains {irreplaceableHits:N0} documents/code/photos; review before adding ({GDriveSyncEngine.FormatBytes(uploadableBytes)}).";
            }
            else
            {
                tier = OffsiteTier.NotRecommended;
                reason = heavyHits > irreplaceableHits
                    ? "Mostly large binaries/media — poor fit for slow Wi-Fi offsite backup."
                    : $"General folder ({uploadableCount:N0} files, {GDriveSyncEngine.FormatBytes(uploadableBytes)}).";
            }

            if (oversizedCount > 0 && tier != OffsiteTier.NotRecommended)
            {
                reason += $" ({oversizedCount:N0} oversized files auto-skipped for Wi-Fi safety.)";
            }

            bool alreadyMapped = mappedSet.Contains(folderPath.TrimEnd('\\'));

            return new OffsiteCandidateFolder
            {
                Tier = tier,
                IsSelected = tier == OffsiteTier.Mandatory && !alreadyMapped,
                LocalPath = folderPath,
                DisplayName = folderName,
                TargetRemoteParentId = "root",
                TargetRemoteFolderName = folderName,
                SyncDirectlyIntoParent = false,
                SuggestedRemotePath = $"My Drive / {folderName}",
                UploadableFileCount = uploadableCount,
                UploadableBytes = uploadableBytes,
                OversizedFileCount = oversizedCount,
                OversizedBytes = oversizedBytes,
                LargestFileBytes = largestFile,
                Reason = reason,
                AlreadyMapped = alreadyMapped
            };
        }
    }
}
