using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using xBackup.GDrive;

namespace xBackup
{
    public partial class OffsiteAdvisorWindow : Window
    {
        public sealed class DriveOption
        {
            public string DriveRoot { get; init; } = string.Empty;
            public string Label { get; init; } = string.Empty;
            public bool IsSelected { get; set; }
        }

        private readonly GDriveSettings _settings;
        private readonly GDriveIndexStore _store;
        private readonly GoogleDriveApiClient _api;
        private readonly ObservableCollection<DriveOption> _drives = [];
        private readonly List<OffsiteCandidateFolder> _allCandidates = [];
        private CancellationTokenSource? _scanCts;
        private bool _isScanning;

        public List<GDriveFolderMapping> AddedMappings { get; } = [];

        public OffsiteAdvisorWindow(GDriveSettings settings, GDriveIndexStore store, GoogleDriveApiClient api)
        {
            _settings = settings;
            _store = store;
            _api = api;

            InitializeComponent();
            Loaded += (_, _) => DwmThemeHelper.ClampToWorkArea(this, centerInOwnerOrWorkArea: true);
            Closing += (_, _) => _scanCts?.Cancel();

            TxtAdvisorMaxMb.Text = Math.Max(0, _settings.MaxFileSizeMb).ToString();
            ChkAdvisorFollowSymlinks.IsChecked = _settings.FollowSymlinks;

            PopulateDrives();
            LoadCachedScanResults();
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            DwmThemeHelper.ApplyDarkWindowChrome(this);
            DwmThemeHelper.ClampToWorkArea(this, centerInOwnerOrWorkArea: true);
        }

        private void PopulateDrives()
        {
            _drives.Clear();
            foreach (var d in DriveInfo.GetDrives())
            {
                if (d.DriveType == DriveType.Fixed && d.IsReady)
                {
                    string vol = string.IsNullOrWhiteSpace(d.VolumeLabel) ? "Local Disk" : d.VolumeLabel;
                    _drives.Add(new DriveOption
                    {
                        DriveRoot = d.Name,
                        Label = $"{d.Name.TrimEnd('\\')} ({vol})",
                        IsSelected = d.Name.StartsWith("C:", StringComparison.OrdinalIgnoreCase)
                    });
                }
            }
            DriveCheckList.ItemsSource = _drives;
        }

        private void LoadCachedScanResults()
        {
            try
            {
                if (!File.Exists(GDriveSettings.OffsiteScanResultsPath)) return;
                var loaded = JsonSerializer.Deserialize<List<OffsiteCandidateFolder>>(
                    File.ReadAllText(GDriveSettings.OffsiteScanResultsPath));
                if (loaded is { Count: > 0 })
                {
                    var mapped = new HashSet<string>(
                        _settings.FolderMappings.Select(m => m.LocalPath.Trim().TrimEnd('\\')),
                        StringComparer.OrdinalIgnoreCase);

                    _allCandidates.Clear();
                    foreach (var c in loaded)
                    {
                        c.AlreadyMapped = mapped.Contains(c.LocalPath.TrimEnd('\\'));
                        c.PropertyChanged += Candidate_PropertyChanged;
                        _allCandidates.Add(c);
                    }
                    RefreshFilteredList();
                    TxtAdvisorStatus.Text = $"Loaded previous scan ({_allCandidates.Count:N0} folders). Click 'Scan Selected Drives' to refresh.";
                }
            }
            catch { }
        }

        private void SaveCachedScanResults()
        {
            try
            {
                string json = JsonSerializer.Serialize(_allCandidates, new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(GDriveSettings.OffsiteScanResultsPath, json);
            }
            catch { }
        }

        private async void BtnRunAdvisorScan_Click(object sender, RoutedEventArgs e)
        {
            if (_isScanning)
            {
                _scanCts?.Cancel();
                return;
            }

            var chosenDrives = _drives.Where(d => d.IsSelected).Select(d => d.DriveRoot).ToList();
            if (chosenDrives.Count == 0)
            {
                DarkMessageBox.Show(this, "Select at least one drive to scan.", "No Drives Selected", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (!int.TryParse(TxtAdvisorMaxMb.Text.Trim(), out int maxMb) || maxMb < 0)
                maxMb = 100;

            bool followSymlinks = ChkAdvisorFollowSymlinks.IsChecked == true;
            var mappedPaths = _settings.FolderMappings.Select(m => m.LocalPath).ToList();

            _isScanning = true;
            _scanCts = new CancellationTokenSource();
            BtnRunAdvisorScan.Content = "Cancel Scan";
            PrgAdvisor.IsIndeterminate = true;

            try
            {
                var progress = new Progress<string>(msg => TxtAdvisorStatus.Text = msg);
                var results = await Task.Run(() =>
                    OffsiteRecommendationScanner.ScanSelectedDrives(
                        chosenDrives, maxMb, followSymlinks, mappedPaths, progress, _scanCts.Token));

                foreach (var old in _allCandidates)
                    old.PropertyChanged -= Candidate_PropertyChanged;
                _allCandidates.Clear();

                foreach (var c in results)
                {
                    c.PropertyChanged += Candidate_PropertyChanged;
                    _allCandidates.Add(c);
                }

                SaveCachedScanResults();
                RefreshFilteredList();
                TxtAdvisorStatus.Text = $"Scan complete: {_allCandidates.Count:N0} candidate folder(s) found across {string.Join(", ", chosenDrives)}.";
            }
            catch (OperationCanceledException)
            {
                TxtAdvisorStatus.Text = "Scan cancelled.";
            }
            catch (Exception ex)
            {
                TxtAdvisorStatus.Text = $"Scan failed: {ex.Message}";
            }
            finally
            {
                _isScanning = false;
                BtnRunAdvisorScan.Content = "Scan Selected Drives";
                PrgAdvisor.IsIndeterminate = false;
                _scanCts?.Dispose();
                _scanCts = null;
            }
        }

        private void Candidate_PropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(OffsiteCandidateFolder.IsSelected))
                UpdateSelectionSummary();
        }

        private void Filter_Changed(object sender, RoutedEventArgs e) => RefreshFilteredList();

        private void RefreshFilteredList()
        {
            if (CandidateItems == null) return;

            int mCount = _allCandidates.Count(c => c.Tier == OffsiteTier.Mandatory);
            int rCount = _allCandidates.Count(c => c.Tier == OffsiteTier.Recommended);
            int sCount = _allCandidates.Count(c => c.Tier == OffsiteTier.NotRecommended);

            FilterAll.Content = $"All ({_allCandidates.Count})";
            FilterMandatory.Content = $"Mandatory ({mCount})";
            FilterRecommended.Content = $"Review ({rCount})";
            FilterSkipped.Content = $"Skipped / Large ({sCount})";

            IEnumerable<OffsiteCandidateFolder> filtered = _allCandidates;
            if (FilterMandatory.IsChecked == true)
                filtered = _allCandidates.Where(c => c.Tier == OffsiteTier.Mandatory);
            else if (FilterRecommended.IsChecked == true)
                filtered = _allCandidates.Where(c => c.Tier == OffsiteTier.Recommended);
            else if (FilterSkipped.IsChecked == true)
                filtered = _allCandidates.Where(c => c.Tier == OffsiteTier.NotRecommended);

            CandidateItems.ItemsSource = filtered.ToList();
            UpdateSelectionSummary();
        }

        private void UpdateSelectionSummary()
        {
            var selected = _allCandidates.Where(c => c.IsSelected).ToList();
            long totalBytes = selected.Sum(c => c.UploadableBytes);
            TxtSelectionSummary.Text = $"{selected.Count} folder(s) selected • {GDriveSyncEngine.FormatBytes(totalBytes)} Wi-Fi upload total";
        }

        private void BtnSelectMandatory_Click(object sender, RoutedEventArgs e)
        {
            foreach (var c in _allCandidates)
            {
                if (c.Tier == OffsiteTier.Mandatory)
                    c.IsSelected = true;
            }
            UpdateSelectionSummary();
        }

        private void BtnChangeCandidateDest_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button btn || btn.Tag is not OffsiteCandidateFolder candidate) return;

            var picker = new DriveFolderPickerWindow(
                _store,
                _api,
                candidate.TargetRemoteParentId,
                candidate.TargetRemoteFolderName,
                candidate.SyncDirectlyIntoParent)
            {
                Owner = this
            };

            if (picker.ShowDialog() == true)
            {
                candidate.TargetRemoteParentId = picker.SelectedParentFolderId;
                candidate.TargetRemoteFolderName = picker.TargetFolderName;
                candidate.SyncDirectlyIntoParent = picker.SyncDirectlyIntoParent;
                candidate.SuggestedRemotePath = picker.ResolvedDisplayPath;
                SaveCachedScanResults();
            }
        }

        private void BtnClose_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
            Close();
        }

        private void BtnAddSelected_Click(object sender, RoutedEventArgs e)
        {
            AddedMappings.Clear();
            foreach (var c in _allCandidates.Where(x => x.IsSelected))
            {
                AddedMappings.Add(new GDriveFolderMapping
                {
                    LocalPath = c.LocalPath,
                    DisplayName = c.DisplayName,
                    RemoteParentFolderId = c.TargetRemoteParentId,
                    RemoteTargetFolderName = c.TargetRemoteFolderName,
                    SyncDirectlyIntoParent = c.SyncDirectlyIntoParent,
                    RemoteDisplayPath = c.SuggestedRemotePath,
                    FollowSymlinks = ChkAdvisorFollowSymlinks.IsChecked == true,
                    IsEnabled = true
                });
            }

            if (AddedMappings.Count == 0)
            {
                DarkMessageBox.Show(this, "Select at least one folder to add to Google Drive offsite backup.", "Nothing Selected", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            DialogResult = true;
            Close();
        }
    }
}
