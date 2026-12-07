using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;

namespace xBackup
{
    public partial class SettingsWindow : Window
    {
        public SettingsWindow()
        {
            InitializeComponent();
            Loaded += (_, _) => DwmThemeHelper.ClampToWorkArea(this, centerInOwnerOrWorkArea: true);
            LoadRootNodes();
            TxtRetentionDays.Text = GlobalExclusions.RetentionDays.ToString();
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            DwmThemeHelper.ApplyDarkWindowChrome(this);
            DwmThemeHelper.ClampToWorkArea(this, centerInOwnerOrWorkArea: true);
        }

        private void LoadRootNodes()
        {
            try
            {
                DriveInfo[] allDrives = DriveInfo.GetDrives();
                foreach (DriveInfo d in allDrives)
                {
                    if (d.DriveType == DriveType.Fixed && d.IsReady)
                    {
                        var driveNode = new FileSystemNode
                        {
                            Name = $"Drive {d.Name} ({d.VolumeLabel})",
                            FullPath = d.Name,
                            IsDirectory = true
                        };
                        driveNode.InitializeState();
                        driveNode.Children.Add(new FileSystemNode { Name = "Loading..." });
                        FileTreeView.Items.Add(driveNode);
                    }
                }
            }
            catch (Exception ex)
            {
                DarkMessageBox.Show($"Failed to initialize drive tree: {ex.Message}", "Initialization Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void BtnCancel_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }

        private void BtnSave_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var newIncludedPaths = new HashSet<string>();
                var newExclusions = new HashSet<string>();
                var selectedDrives = new HashSet<string>();

                foreach (FileSystemNode rootNode in FileTreeView.Items)
                {
                    if (rootNode.IsChecked != false)
                    {
                        selectedDrives.Add(rootNode.FullPath.ToUpperInvariant());
                    }
                    CollectScopesFromNode(rootNode, newIncludedPaths, newExclusions);
                }

                // Update the global list and persist to json config cache
                int rentDays = 90;
                if (!int.TryParse(TxtRetentionDays.Text, out rentDays) || rentDays <= 0)
                {
                    DarkMessageBox.Show("Please enter a valid number of days for history retention (minimum 1).", "Invalid Setting", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                GlobalExclusions.UpdateSettings(newIncludedPaths, newExclusions, selectedDrives, rentDays);

                Close();
            }
            catch (Exception ex)
            {
                DarkMessageBox.Show($"Error saving exclusions: {ex.Message}", "Save Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void CollectScopesFromNode(FileSystemNode node, HashSet<string> includedPaths, HashSet<string> exclusions)
        {
            if (node.IsAutoExcluded) return;

            string norm = GlobalExclusions.NormalizePath(node.FullPath);

            if (node.IsChecked == true)
            {
                // Fully selected folder/file: add as an included root so all future new
                // files and subfolders under this path are automatically backed up.
                includedPaths.Add(norm);
                return;
            }

            if (node.IsChecked == false)
            {
                exclusions.Add(norm);
                return;
            }

            // Partially selected (Indeterminate): do NOT add this folder itself to includedPaths,
            // so future new items added directly inside it are NOT auto-included.
            // If unloaded, preserve previously saved included roots and exclusions underneath.
            if (node.IsChecked == null && node.Children.Count == 1 && node.Children[0].Name == "Loading...")
            {
                foreach (var incl in GlobalExclusions.GetIncludedPathsUnderPath(node.FullPath))
                {
                    includedPaths.Add(incl);
                }
                foreach (var excl in GlobalExclusions.GetExclusionsUnderPath(node.FullPath))
                {
                    exclusions.Add(excl);
                }
                return;
            }

            foreach (var child in node.Children)
            {
                if (child.Name != "Loading...")
                {
                    CollectScopesFromNode(child, includedPaths, exclusions);
                }
            }
        }
    }
}
