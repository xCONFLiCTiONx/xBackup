using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using xBackup.Models;

namespace xBackup
{
    public class SnapshotDisplay
    {
        public int Id { get; set; }
        public string Name { get; set; } = string.Empty;
    }

    public partial class RestoreWindow : Window
    {
        private readonly BackupCatalog _catalog;
        private readonly string _mountedDrive;
        public List<RestoreNode> SelectedNodes { get; private set; } = new();
        public int SelectedSnapshotId { get; private set; }
        public string? TargetPath { get; private set; }
        public bool Overwrite { get; private set; }
        public bool FullRestore { get; private set; }

        public RestoreWindow(BackupCatalog catalog, string mountedDrive)
        {
            InitializeComponent();
            _catalog = catalog;
            _mountedDrive = mountedDrive;
            Loaded += (_, _) => DwmThemeHelper.ClampToWorkArea(this, centerInOwnerOrWorkArea: true);
            LoadSnapshots();
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            DwmThemeHelper.ApplyDarkWindowChrome(this);
            DwmThemeHelper.ClampToWorkArea(this, centerInOwnerOrWorkArea: true);
        }

        private void LoadSnapshots()
        {
            var items = new List<SnapshotDisplay>
            {
                new SnapshotDisplay { Id = -1, Name = "Latest Versions (All Files)" }
            };

            var snapshots = _catalog.GetSnapshots();
            foreach (var s in snapshots)
            {
                items.Add(new SnapshotDisplay
                {
                    Id = s.Id,
                    Name = $"Snapshot - {s.SnapshotDate:yyyy-MM-dd HH:mm:ss}"
                });
            }

            CboSnapshots.ItemsSource = items;
            CboSnapshots.DisplayMemberPath = "Name";
            CboSnapshots.SelectedValuePath = "Id";
            if (items.Count > 0)
            {
                CboSnapshots.SelectedIndex = 0;
            }
        }

        private async void CboSnapshots_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (CboSnapshots.SelectedValue is int snapId)
            {
                SelectedSnapshotId = snapId;
                // Run loading on a background task to keep UI responsive and prevent dispatcher crashes
                await Task.Run(async () =>
                {
                    await LoadFileTree(snapId);
                });
            }
        }

        private async Task LoadFileTree(int snapshotId)
        {
            try
            {
                Dispatcher.Invoke(() =>
                {
                    PrgLoading.Visibility = Visibility.Visible;
                    TxtNoData.Visibility = Visibility.Collapsed;
                    RestoreTreeView.ItemsSource = null;
                });

                List<(BackupFile file, FileVersion version)> files;
                if (snapshotId == -1)
                {
                    files = _catalog.GetLatestFiles();
                }
                else
                {
                    files = _catalog.GetFilesAtSnapshot(snapshotId);
                }

                var roots = BuildTree(files);

                Dispatcher.Invoke(() =>
                {
                    RestoreTreeView.ItemsSource = roots;
                    if (roots.Count == 0)
                    {
                        TxtNoData.Text = "No files found.";
                        TxtNoData.Visibility = Visibility.Visible;
                    }
                });
            }
            catch (Exception ex)
            {
                Dispatcher.Invoke(() =>
                {
                    DarkMessageBox.Show($"Failed to load file tree: {ex.Message}\n\nPlease try selecting the snapshot again.", "Load Error", MessageBoxButton.OK, MessageBoxImage.Error);
                    TxtNoData.Text = "Error loading files. Please retry.";
                    TxtNoData.Visibility = Visibility.Visible;
                });
            }
            finally
            {
                Dispatcher.Invoke(() => PrgLoading.Visibility = Visibility.Collapsed);
            }
        }

        private List<RestoreNode> BuildTree(List<(BackupFile file, FileVersion version)> files)
        {
            var rootNodes = new Dictionary<string, RestoreNode>(StringComparer.OrdinalIgnoreCase);
            var folderLookup = new Dictionary<string, RestoreNode>(StringComparer.OrdinalIgnoreCase);

            foreach (var item in files)
            {
                string path = item.file.SourcePath;
                string[] parts = path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

                if (parts.Length == 0) continue;

                string currentPath = "";
                RestoreNode? parent = null;

                for (int i = 0; i < parts.Length; i++)
                {
                    string part = parts[i];
                    if (i == 0 && part.EndsWith(":")) part += "\\"; // Drive root normalization

                    currentPath = string.IsNullOrEmpty(currentPath) ? part : Path.Combine(currentPath, part);

                    bool isFile = (i == parts.Length - 1);

                    if (!folderLookup.TryGetValue(currentPath, out var node))
                    {
                        node = new RestoreNode
                        {
                            Name = part,
                            FullPath = currentPath,
                            IsDirectory = !isFile,
                            Parent = parent,
                            Version = isFile ? item.version : null
                        };

                        if (parent == null)
                        {
                            rootNodes[currentPath] = node;
                        }
                        else
                        {
                            parent.Children.Add(node);
                        }
                        folderLookup[currentPath] = node;
                    }
                    else if (isFile)
                    {
                        // Should not happen with UNIQUE NormalizedPath but safety first
                        node.Version = item.version;
                    }

                    parent = node;
                }
            }

            var sortedRoots = rootNodes.Values.ToList();
            sortedRoots.Sort(ExplorerNodeComparer.Instance);
            SortChildrenRecursively(sortedRoots);
            return sortedRoots;
        }

        private static void SortChildrenRecursively(IEnumerable<RestoreNode> roots)
        {
            var stack = new Stack<RestoreNode>(roots);
            while (stack.Count > 0)
            {
                var node = stack.Pop();
                if (node.Children.Count == 0) continue;

                if (node.Children.Count > 1)
                {
                    var sorted = new List<RestoreNode>(node.Children);
                    sorted.Sort(ExplorerNodeComparer.Instance);
                    node.Children.Clear();
                    foreach (var child in sorted)
                    {
                        node.Children.Add(child);
                    }
                }

                foreach (var child in node.Children)
                {
                    if (child.IsDirectory && child.Children.Count > 0)
                    {
                        stack.Push(child);
                    }
                }
            }
        }

        private sealed class ExplorerNodeComparer : IComparer<RestoreNode>
        {
            public static readonly ExplorerNodeComparer Instance = new();

            [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
            private static extern int StrCmpLogicalW(string psz1, string psz2);

            public int Compare(RestoreNode? x, RestoreNode? y)
            {
                if (ReferenceEquals(x, y)) return 0;
                if (x is null) return -1;
                if (y is null) return 1;

                // Folders first, files second (exact Windows Explorer behavior)
                int dirCompare = y.IsDirectory.CompareTo(x.IsDirectory);
                if (dirCompare != 0) return dirCompare;

                // Natural alphabetical sort identical to Windows Explorer
                int nameCompare = StrCmpLogicalW(x.Name, y.Name);
                if (nameCompare != 0) return nameCompare;

                return StringComparer.OrdinalIgnoreCase.Compare(x.Name, y.Name);
            }
        }

        private void RbRestoreMode_Changed(object sender, RoutedEventArgs e)
        {
            if (TxtDestLabel == null) return;

            bool isSelective = RbSelectiveRestore.IsChecked == true;
            TxtDestLabel.Visibility = isSelective ? Visibility.Visible : Visibility.Collapsed;
            GridDestPicker.Visibility = isSelective ? Visibility.Visible : Visibility.Collapsed;
            TxtFullRestoreInfo.Visibility = isSelective ? Visibility.Collapsed : Visibility.Visible;
        }

        private void BtnBrowseDest_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new Microsoft.Win32.OpenFolderDialog
            {
                Title = "Select Restore Destination"
            };
            if (dialog.ShowDialog() == true)
            {
                TxtDestPath.Text = dialog.FolderName;
            }
        }

        private void BtnSelectAll_Click(object sender, RoutedEventArgs e)
        {
            if (RestoreTreeView.ItemsSource is IEnumerable<RestoreNode> roots)
            {
                foreach (var root in roots) root.IsChecked = true;
            }
        }

        private void BtnClearAll_Click(object sender, RoutedEventArgs e)
        {
            if (RestoreTreeView.ItemsSource is IEnumerable<RestoreNode> roots)
            {
                foreach (var root in roots) root.IsChecked = false;
            }
        }

        private void BtnCancel_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
            Close();
        }

        private void BtnRestore_Click(object sender, RoutedEventArgs e)
        {
            if (RbSelectiveRestore.IsChecked == true && string.IsNullOrWhiteSpace(TxtDestPath.Text))
            {
                DarkMessageBox.Show("Please select a destination folder for selective restore.", "Destination Required", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            FullRestore = RbFullRestore.IsChecked == true;
            TargetPath = TxtDestPath.Text;
            Overwrite = ChkOverwrite.IsChecked ?? false;

            if (FullRestore)
            {
                var result = DarkMessageBox.Show(
                    "You are about to restore files to their ORIGINAL locations. Existing files may be overwritten.\n\nContinue?",
                    "Confirm Full Restore",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning
                );
                if (result != MessageBoxResult.Yes) return;
            }

            // Collect selected files
            SelectedNodes.Clear();
            if (RestoreTreeView.ItemsSource is IEnumerable<RestoreNode> roots)
            {
                foreach (var root in roots)
                {
                    CollectSelectedFiles(root, SelectedNodes);
                }
            }

            if (SelectedNodes.Count == 0)
            {
                DarkMessageBox.Show("No files selected for restore.", "Selection Empty", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            DialogResult = true;
            Close();
        }

        private void CollectSelectedFiles(RestoreNode node, List<RestoreNode> selected)
        {
            if (node.IsChecked == false) return;

            if (!node.IsDirectory)
            {
                if (node.IsChecked == true)
                {
                    selected.Add(node);
                }
            }
            else
            {
                foreach (var child in node.Children)
                {
                    CollectSelectedFiles(child, selected);
                }
            }
        }
    }
}
