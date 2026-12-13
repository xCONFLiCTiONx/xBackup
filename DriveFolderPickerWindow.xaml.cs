using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using xBackup.GDrive;

namespace xBackup
{
    public partial class DriveFolderPickerWindow : Window
    {
        [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
        private static extern int StrCmpLogicalW(string psz1, string psz2);

        public sealed class DriveFolderNode : INotifyPropertyChanged
        {
            private bool _isExpanded;
            private bool _isSelected;
            private bool _childrenLoaded;

            public string Id { get; init; } = "root";
            public string Name { get; init; } = "My Drive";
            public string DisplayPath { get; init; } = "My Drive";
            public ObservableCollection<DriveFolderNode> Children { get; } = [];

            public bool IsExpanded
            {
                get => _isExpanded;
                set
                {
                    if (_isExpanded != value)
                    {
                        _isExpanded = value;
                        OnPropertyChanged();
                        if (_isExpanded && !_childrenLoaded)
                        {
                            LoadChildren();
                        }
                    }
                }
            }

            public bool IsSelected
            {
                get => _isSelected;
                set
                {
                    if (_isSelected != value)
                    {
                        _isSelected = value;
                        OnPropertyChanged();
                    }
                }
            }

            private readonly GDriveIndexStore _store;

            public DriveFolderNode(GDriveIndexStore store, string id, string name, string displayPath, bool isRoot = false)
            {
                _store = store;
                Id = id;
                Name = name;
                DisplayPath = displayPath;
                if (isRoot)
                {
                    LoadChildren();
                    _isExpanded = true;
                }
                else
                {
                    Children.Add(new DriveFolderNode(store));
                }
            }

            private DriveFolderNode(GDriveIndexStore store)
            {
                _store = store;
                Id = "__placeholder__";
                Name = "Loading...";
                _childrenLoaded = true;
            }

            public void LoadChildren(bool force = false)
            {
                if (_childrenLoaded && !force) return;
                _childrenLoaded = true;
                Children.Clear();

                var kids = _store.GetChildFolders(Id);
                kids.Sort((a, b) => StrCmpLogicalW(a.Name, b.Name));
                foreach (var k in kids)
                {
                    string path = DisplayPath == "My Drive" ? $"My Drive / {k.Name}" : $"{DisplayPath} / {k.Name}";
                    Children.Add(new DriveFolderNode(_store, k.Id, k.Name, path));
                }
            }

            public event PropertyChangedEventHandler? PropertyChanged;
            private void OnPropertyChanged([CallerMemberName] string? prop = null) =>
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
        }

        private readonly GDriveIndexStore _store;
        private readonly GoogleDriveApiClient _api;
        private readonly bool _pickSingleRootOnly;
        private string _selectedFolderId = "root";
        private string _selectedFolderDisplay = "My Drive";
        private bool _isInitializing = true;

        public string SelectedParentFolderId { get; private set; } = "root";
        public string TargetFolderName { get; private set; } = string.Empty;
        public bool SyncDirectlyIntoParent { get; private set; }
        public string ResolvedDisplayPath { get; private set; } = "My Drive";

        public DriveFolderPickerWindow(
            GDriveIndexStore store,
            GoogleDriveApiClient api,
            string initialParentId = "root",
            string initialSubfolderName = "",
            bool syncDirectly = false,
            bool pickSingleRootOnly = false)
        {
            _store = store;
            _api = api;
            _pickSingleRootOnly = pickSingleRootOnly;

            InitializeComponent();
            Loaded += (_, _) => DwmThemeHelper.ClampToWorkArea(this, centerInOwnerOrWorkArea: true);

            _selectedFolderId = string.IsNullOrWhiteSpace(initialParentId) ? "root" : initialParentId;
            _selectedFolderDisplay = _store.GetFolderDisplayPath(_selectedFolderId);

            if (_pickSingleRootOnly)
            {
                TxtPickerSubtitle.Text = "Select the default main Google Drive backup folder";
                SubfolderOptionsPanel.Visibility = Visibility.Collapsed;
            }
            else
            {
                TxtSubfolderName.Text = initialSubfolderName;
                RadIntoSubfolder.IsChecked = !syncDirectly;
                RadDirectIntoSelected.IsChecked = syncDirectly;
            }

            if (_selectedFolderId != "root")
            {
                TxtManualFolderId.Text = _selectedFolderId;
            }

            PopulateTree();
            _isInitializing = false;
            UpdatePreview();
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            DwmThemeHelper.ApplyDarkWindowChrome(this);
            DwmThemeHelper.ClampToWorkArea(this, centerInOwnerOrWorkArea: true);
        }

        private void PopulateTree()
        {
            DriveTree.Items.Clear();
            var root = new DriveFolderNode(_store, "root", "My Drive", "My Drive", isRoot: true)
            {
                IsSelected = _selectedFolderId == "root"
            };
            DriveTree.Items.Add(root);
        }

        private void DriveTree_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
        {
            if (_isInitializing) return;
            if (e.NewValue is DriveFolderNode node && node.Id != "__placeholder__")
            {
                _selectedFolderId = node.Id;
                _selectedFolderDisplay = node.DisplayPath;
                TxtManualFolderId.Text = node.Id == "root" ? string.Empty : node.Id;
                UpdatePreview();
            }
        }

        private void OptionChanged(object sender, RoutedEventArgs e)
        {
            if (_isInitializing) return;
            if (TxtSubfolderName != null)
                TxtSubfolderName.IsEnabled = RadIntoSubfolder.IsChecked == true;
            UpdatePreview();
        }

        private void TxtSubfolderName_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (!_isInitializing) UpdatePreview();
        }

        private void TxtManualFolderId_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (_isInitializing) return;
            string raw = GDriveFolderMapping.NormalizeDriveId(TxtManualFolderId.Text, allowEmpty: true);
            if (!string.IsNullOrWhiteSpace(raw))
            {
                _selectedFolderId = raw;
                _selectedFolderDisplay = _store.GetFolderDisplayPath(raw);
            }
            else
            {
                _selectedFolderId = "root";
                _selectedFolderDisplay = "My Drive";
            }
            UpdatePreview();
        }

        private void UpdatePreview()
        {
            if (TxtDestinationPreview == null) return;
            if (_pickSingleRootOnly || RadDirectIntoSelected.IsChecked == true)
            {
                TxtDestinationPreview.Text = $"Destination: {_selectedFolderDisplay}";
            }
            else
            {
                string sub = TxtSubfolderName.Text.Trim();
                string preview = string.IsNullOrEmpty(sub)
                    ? _selectedFolderDisplay
                    : $"{_selectedFolderDisplay} / {sub}";
                TxtDestinationPreview.Text = $"Destination: {preview}";
            }
        }

        private async void BtnRefreshDriveTree_Click(object sender, RoutedEventArgs e)
        {
            if (!_api.IsConnected)
            {
                DarkMessageBox.Show(this, "Connect to Google Drive first to refresh live folders.", "Not Connected", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            BtnRefreshDriveTree.IsEnabled = false;
            TxtPickerStatus.Text = "Refreshing folder tree from Google Drive...";
            try
            {
                string targetId = _selectedFolderId;
                await Task.Run(() => _api.ListSubfoldersLiveAsync(targetId, _store));
                PopulateTree();
                TxtPickerStatus.Text = "Refreshed folders from Google Drive.";
            }
            catch (Exception ex)
            {
                TxtPickerStatus.Text = $"Refresh failed: {ex.Message}";
            }
            finally
            {
                BtnRefreshDriveTree.IsEnabled = true;
            }
        }

        private async void BtnNewRemoteFolder_Click(object sender, RoutedEventArgs e)
        {
            if (!_api.IsConnected)
            {
                DarkMessageBox.Show(this, "Connect to Google Drive first to create a remote folder.", "Not Connected", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            string? name = PromptFolderName();
            if (string.IsNullOrWhiteSpace(name)) return;

            BtnNewRemoteFolder.IsEnabled = false;
            TxtPickerStatus.Text = $"Creating '{name}' in {_selectedFolderDisplay}...";
            try
            {
                string parentId = _selectedFolderId;
                string newId = await Task.Run(() => _api.GetOrCreateFolderAsync(name.Trim(), parentId, _store));
                _selectedFolderId = newId;
                _selectedFolderDisplay = _store.GetFolderDisplayPath(newId);
                TxtManualFolderId.Text = newId;
                PopulateTree();
                UpdatePreview();
                TxtPickerStatus.Text = $"Created folder '{name}'.";
            }
            catch (Exception ex)
            {
                DarkMessageBox.Show(this, $"Failed to create folder:\n{ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                BtnNewRemoteFolder.IsEnabled = true;
            }
        }

        private string? PromptFolderName()
        {
            var dlg = new Window
            {
                Title = "Create Google Drive Folder",
                Width = 400,
                Height = 165,
                ResizeMode = ResizeMode.NoResize,
                Owner = this,
                ShowInTaskbar = false,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Background = Background,
                Foreground = Foreground
            };
            dlg.SourceInitialized += (_, _) =>
            {
                DwmThemeHelper.ApplyDarkWindowChrome(dlg);
                DwmThemeHelper.ClampToWorkArea(dlg, centerInOwnerOrWorkArea: true);
            };

            var root = new Grid { Margin = new Thickness(16) };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var lbl = new TextBlock { Text = $"New folder inside '{_selectedFolderDisplay}':", Margin = new Thickness(0, 0, 0, 8) };
            var tb = new TextBox { Margin = new Thickness(0, 0, 0, 12) };
            var btns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            var cancelBtn = new Button { Content = "Cancel", Margin = new Thickness(0, 0, 8, 0), IsCancel = true };
            var okBtn = new Button { Content = "Create", IsDefault = true, Style = (Style)FindResource("SolidAccentButtonStyle") };

            string? result = null;
            cancelBtn.Click += (_, _) => dlg.Close();
            okBtn.Click += (_, _) => { result = tb.Text.Trim(); dlg.Close(); };
            btns.Children.Add(cancelBtn);
            btns.Children.Add(okBtn);

            Grid.SetRow(lbl, 0);
            Grid.SetRow(tb, 1);
            Grid.SetRow(btns, 2);
            root.Children.Add(lbl);
            root.Children.Add(tb);
            root.Children.Add(btns);
            dlg.Content = root;
            tb.Focus();
            dlg.ShowDialog();
            return result;
        }

        private void BtnCancel_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
            Close();
        }

        private void BtnOk_Click(object sender, RoutedEventArgs e)
        {
            SelectedParentFolderId = string.IsNullOrWhiteSpace(_selectedFolderId) ? "root" : _selectedFolderId;
            if (_pickSingleRootOnly)
            {
                SyncDirectlyIntoParent = true;
                TargetFolderName = string.Empty;
                ResolvedDisplayPath = _selectedFolderDisplay;
            }
            else
            {
                SyncDirectlyIntoParent = RadDirectIntoSelected.IsChecked == true;
                TargetFolderName = SyncDirectlyIntoParent ? string.Empty : TxtSubfolderName.Text.Trim();
                if (!SyncDirectlyIntoParent && string.IsNullOrWhiteSpace(TargetFolderName))
                {
                    DarkMessageBox.Show(this, "Enter a subfolder name or choose 'Sync files directly inside the selected Drive folder'.", "Subfolder Required", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                ResolvedDisplayPath = SyncDirectlyIntoParent
                    ? _selectedFolderDisplay
                    : $"{_selectedFolderDisplay} / {TargetFolderName}";
            }

            DialogResult = true;
            Close();
        }
    }
}
