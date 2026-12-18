using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Data.Sqlite;
using xBackup.GDrive;
using xBackup.Models;

namespace xBackup
{
    public partial class MainWindow : Window
    {
        private string? _currentFilePath;
        private string? CurrentFilePath
        {
            get => _currentFilePath;
            set
            {
                _currentFilePath = value;
                TxtProgressDetails.ToolTip = value;
            }
        }

        private static readonly Brush AccentBrushColor = (Brush)new BrushConverter().ConvertFromString("#F38020")!;
        private static readonly Brush AccentBrightBrush = (Brush)new BrushConverter().ConvertFromString("#FAAD3F")!;
        private static readonly Brush SuccessBrushColor = (Brush)new BrushConverter().ConvertFromString("#22C55E")!;
        private static readonly Brush DangerBrushColor = (Brush)new BrushConverter().ConvertFromString("#EF4444")!;
        private static readonly Brush MutedBrushColor = (Brush)new BrushConverter().ConvertFromString("#A1A1AA")!;
        private static readonly Brush DefaultTextBrush = (Brush)new BrushConverter().ConvertFromString("#F4F4F5")!;

        public enum IntegrityCheckCycle
        {
            Disabled,
            Daily,
            Weekly,
            Monthly,
            Yearly
        }

        private string _destinationRoot = string.Empty;
        private IntegrityCheckCycle _integrityCheckCycle = IntegrityCheckCycle.Disabled;
        private LocalChangeDetectionMode _changeDetectionMode = LocalChangeDetectionMode.FastMetadata;
        private ServerSettings _serverSettings = new();
        private GDriveSettings _gdriveSettings = new();
        private GDriveSyncEngine? _gdriveEngine;
        private readonly ObservableCollection<GDriveFolderMapping> _gdriveMappings = [];
        private bool _isTrayMode = false;
        private WindowState _lastNonMinimizedState = WindowState.Normal;

        private bool _isProcessing = false;
        private bool _isVerifying = false;
        private bool _isVhdxMountedManual = false;
        private bool _isServerVhdxMountedManual = false;
        private string _homeDetectedFs = string.Empty;
        private string _serverDetectedFs = string.Empty;
        private System.Windows.Threading.DispatcherTimer? _apiQuotaRefreshTimer;
        private bool _isClosingInProgress = false;
        private bool _isCleanupDone = false;
        private bool _isForceExit = false;
        private bool _isInitializing = true;
        private bool _backgroundServicesInitialized = false;
        private readonly bool _isSilentMode = false;

        private H.NotifyIcon.TaskbarIcon? _notifyIcon;
        private System.Drawing.Icon? _trayIcon;
        private readonly List<string> _errorDetailsReport = [];
        private CancellationTokenSource? _cts;

        public class BackupCheckpoint
        {
            public DateTime Timestamp { get; set; }
            public List<string> FilesToProcess { get; set; } = [];
            public int CurrentIndex { get; set; }
            public string DestinationRoot { get; set; } = string.Empty;
            public long BackedUpCount { get; set; }
            public long UpToDateCount { get; set; }
            public long LockedCount { get; set; }
            public long TotalBytesMirrored { get; set; }
        }

        public class RelayCommand(Action execute) : ICommand
        {
            public bool CanExecute(object? parameter) => true;
            public void Execute(object? parameter) => execute();
            public event EventHandler? CanExecuteChanged { add { } remove { } }
        }

        public class ScopeDisplayItem
        {
            public string DisplayText { get; set; } = string.Empty;
            public bool IsDrive { get; set; }
        }

        private class WindowPlacementData
        {
            public double Left { get; set; } = -1;
            public double Top { get; set; } = -1;
            public double Width { get; set; } = 1040;
            public double Height { get; set; } = 620;
            public bool IsMaximized { get; set; } = false;
            public string DestinationRoot { get; set; } = string.Empty;
            public int ContainerSizeGb { get; set; } = 200;
            public string MountDriveLetter { get; set; } = "X";
            public bool EnableWeeklyIntegrityInSilent { get; set; } = false;
            public string? IntegrityCheckCycle { get; set; }
            public string? ChangeDetectionMode { get; set; }
        }

        public ICommand ShowWindowCommand { get; }

        public MainWindow(bool silentMode, bool trayMode = false)
        {
            _isSilentMode = silentMode;
            _isTrayMode = trayMode;
            ShowWindowCommand = new RelayCommand(RestoreFromTray);
            InitializeComponent();
            DataContext = this;

            Task.Run(VhdxManager.PreloadDiskpart);

            LoadWindowPlacementSettings();
            GlobalExclusions.Load();
            _serverSettings = ServerSettings.Load();
            _gdriveSettings = GDriveSettings.Load();
            _gdriveEngine = new GDriveSyncEngine(_gdriveSettings);
            _gdriveEngine.OnLog += (lvl, msg) => AppendLog($"[GDrive] {msg}", lvl == "ERROR" ? DangerBrushColor : lvl == "WARN" ? AccentBrightBrush : DefaultTextBrush);
            _gdriveEngine.OnStatusChanged += OnGDriveStatusChanged;

            PopulateServerFields();
            PopulateGDriveFields();
            RefreshBackupScopesDisplay();
            UpdateDashboardSummary();

            TxtLogFilePath.Text = $"Log file: {AppLogger.CurrentLogFilePath}";

            _isInitializing = false;
            Loaded += MainWindow_Loaded;
            StateChanged += MainWindow_StateChanged;
            Closing += MainWindow_Closing;
        }

        private void MainWindow_StateChanged(object? sender, EventArgs e)
        {
            if (WindowState == WindowState.Normal || WindowState == WindowState.Maximized)
            {
                _lastNonMinimizedState = WindowState;
            }
            if (!_isClosingInProgress && WindowState == WindowState.Minimized)
            {
                // Minimize silently to system tray with zero toast/balloon notifications
                SaveWindowPlacementSettings();
                Hide();
            }
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            DwmThemeHelper.ApplyDarkWindowChrome(this);
            DwmThemeHelper.ClampToWorkArea(this, centerInOwnerOrWorkArea: WindowStartupLocation == WindowStartupLocation.CenterScreen);
        }

        // =========================================================================
        // NAVIGATION
        // =========================================================================
        private void Nav_Checked(object sender, RoutedEventArgs e)
        {
            if (_isInitializing || DashboardView == null) return;
            if (sender is not RadioButton rb || rb.Tag is not string tag) return;

            DashboardView.Visibility = tag == "Dashboard" ? Visibility.Visible : Visibility.Collapsed;
            HomePcView.Visibility = tag == "HomePc" ? Visibility.Visible : Visibility.Collapsed;
            ServerView.Visibility = tag == "Server" ? Visibility.Visible : Visibility.Collapsed;
            GDriveView.Visibility = tag == "GDrive" ? Visibility.Visible : Visibility.Collapsed;
            LogsView.Visibility = tag == "Logs" ? Visibility.Visible : Visibility.Collapsed;
            SettingsView.Visibility = tag == "Settings" ? Visibility.Visible : Visibility.Collapsed;

            switch (tag)
            {
                case "Dashboard":
                    PageTitleText.Text = "Dashboard";
                    PageSubtitleText.Text = "Automated incremental backups for Home-PC, Server Backup, and Google Drive";
                    break;
                case "HomePc":
                    PageTitleText.Text = "Home-PC Backup";
                    PageSubtitleText.Text = "Local drive scopes, VHDX container (ReFS/NTFS), restore, and integrity checks";
                    break;
                case "Server":
                    PageTitleText.Text = "Server Backup";
                    PageSubtitleText.Text = "Daily SSH delta mirror onto a dedicated VHDX container";
                    break;
                case "GDrive":
                    PageTitleText.Text = "Google Drive Offsite Backup";
                    PageSubtitleText.Text = "Scan-once MD5 deduplicated offsite protection (Upload-Only by default)";
                    break;
                case "Logs":
                    PageTitleText.Text = "Activity & Logs";
                    PageSubtitleText.Text = "Real-time operations feed mirrored to persistent daily log files";
                    break;
                case "Settings":
                    PageTitleText.Text = "Schedule & Settings";
                    PageSubtitleText.Text = "System tray login autostart, midnight wake task, and integrity policy";
                    break;
            }
        }

        // =========================================================================
        // CONFIG & INITIALIZATION
        // =========================================================================
        private static string GetConfigFilePath()
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string folder = Path.Combine(appData, "SmartBackupEngine");
            if (!Directory.Exists(folder)) Directory.CreateDirectory(folder);
            return Path.Combine(folder, "window_placement.json");
        }

        private static string GetCheckpointFilePath()
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string folder = Path.Combine(appData, "SmartBackupEngine");
            if (!Directory.Exists(folder)) Directory.CreateDirectory(folder);
            return Path.Combine(folder, "backup_checkpoint.json");
        }

        private void SaveCheckpoint(BackupCheckpoint checkpoint)
        {
            try { File.WriteAllText(GetCheckpointFilePath(), JsonSerializer.Serialize(checkpoint)); } catch { }
        }

        private BackupCheckpoint? LoadCheckpoint()
        {
            try
            {
                string path = GetCheckpointFilePath();
                if (File.Exists(path))
                {
                    var checkpoint = JsonSerializer.Deserialize<BackupCheckpoint>(File.ReadAllText(path));
                    if (checkpoint != null && (DateTime.Now - checkpoint.Timestamp).TotalHours < 48)
                        return checkpoint;
                }
            }
            catch { }
            return null;
        }

        private void DeleteCheckpoint()
        {
            try { string path = GetCheckpointFilePath(); if (File.Exists(path)) File.Delete(path); } catch { }
        }

        private void LoadWindowPlacementSettings()
        {
            try
            {
                string path = GetConfigFilePath();
                if (File.Exists(path))
                {
                    var data = JsonSerializer.Deserialize<WindowPlacementData>(File.ReadAllText(path));
                    if (data != null)
                    {
                        _lastNonMinimizedState = data.IsMaximized ? WindowState.Maximized : WindowState.Normal;
                        if (data.IsMaximized && !_isTrayMode && !_isSilentMode)
                        {
                            WindowState = WindowState.Maximized;
                        }

                        if (!string.IsNullOrWhiteSpace(data.DestinationRoot))
                        {
                            TxtDestRoot.Text = data.DestinationRoot;
                            _destinationRoot = data.DestinationRoot;
                        }

                        if (data.ContainerSizeGb > 0) TxtContainerSizeGb.Text = data.ContainerSizeGb.ToString();

                        if (!string.IsNullOrWhiteSpace(data.IntegrityCheckCycle) &&
                            Enum.TryParse<IntegrityCheckCycle>(data.IntegrityCheckCycle, ignoreCase: true, out var parsedCycle))
                        {
                            _integrityCheckCycle = parsedCycle;
                        }
                        else
                        {
                            _integrityCheckCycle = data.EnableWeeklyIntegrityInSilent
                                ? IntegrityCheckCycle.Weekly
                                : IntegrityCheckCycle.Disabled;
                        }
                        SelectIntegrityCycleComboBox(_integrityCheckCycle);
                        UpdateIntegrityCycleHint(_integrityCheckCycle);

                        if (!string.IsNullOrWhiteSpace(data.ChangeDetectionMode) &&
                            Enum.TryParse<LocalChangeDetectionMode>(data.ChangeDetectionMode, ignoreCase: true, out var parsedMode))
                        {
                            _changeDetectionMode = parsedMode;
                        }
                        SelectChangeDetectionComboBox(_changeDetectionMode);
                        UpdateChangeDetectionHint(_changeDetectionMode);

                        SelectComboBoxLetter(CboDriveLetter, data.MountDriveLetter);

                        if (data.Left >= 0 && data.Top >= 0 &&
                            data.Left + 100 < SystemParameters.VirtualScreenWidth &&
                            data.Top + 100 < SystemParameters.VirtualScreenHeight)
                        {
                            var wa = SystemParameters.WorkArea;
                            WindowStartupLocation = WindowStartupLocation.Manual;
                            Width = Math.Clamp(data.Width, 860, Math.Max(860, wa.Width - 16));
                            Height = Math.Clamp(data.Height, 520, Math.Max(520, wa.Height - 16));
                            Left = Math.Clamp(data.Left, wa.Left + 8, Math.Max(wa.Left + 8, wa.Right - Width - 8));
                            Top = Math.Clamp(data.Top, wa.Top + 8, Math.Max(wa.Top + 8, wa.Bottom - Height - 8));
                            return;
                        }
                    }
                }
            }
            catch { }
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        private void SaveWindowPlacementSettings()
        {
            try
            {
                if (IsVisible && (WindowState == WindowState.Normal || WindowState == WindowState.Maximized))
                {
                    _lastNonMinimizedState = WindowState;
                }

                double saveLeft = Left;
                double saveTop = Top;
                double saveWidth = Width;
                double saveHeight = Height;
                if (WindowState != WindowState.Normal && !RestoreBounds.IsEmpty && RestoreBounds.Width > 0 && RestoreBounds.Height > 0)
                {
                    saveLeft = RestoreBounds.Left;
                    saveTop = RestoreBounds.Top;
                    saveWidth = RestoreBounds.Width;
                    saveHeight = RestoreBounds.Height;
                }
                else if (double.IsNaN(saveLeft) || saveLeft <= -10000 || double.IsNaN(saveTop) || saveTop <= -10000 ||
                         double.IsNaN(saveWidth) || saveWidth <= 0 || double.IsNaN(saveHeight) || saveHeight <= 0)
                {
                    saveLeft = -1;
                    saveTop = -1;
                    saveWidth = 1040;
                    saveHeight = 620;
                }

                var data = new WindowPlacementData
                {
                    IsMaximized = _lastNonMinimizedState == WindowState.Maximized,
                    Left = saveLeft,
                    Top = saveTop,
                    Width = saveWidth,
                    Height = saveHeight,
                    DestinationRoot = TxtDestRoot.Text,
                    ContainerSizeGb = GetConfiguredContainerSizeGb(),
                    MountDriveLetter = GetSelectedDriveLetter(CboDriveLetter, "X"),
                    EnableWeeklyIntegrityInSilent = _integrityCheckCycle == IntegrityCheckCycle.Weekly,
                    IntegrityCheckCycle = _integrityCheckCycle.ToString(),
                    ChangeDetectionMode = _changeDetectionMode.ToString()
                };
                File.WriteAllText(GetConfigFilePath(), JsonSerializer.Serialize(data));
            }
            catch { }
        }

        private static void SelectComboBoxLetter(ComboBox cbo, string? letter)
        {
            if (string.IsNullOrWhiteSpace(letter)) return;
            foreach (ComboBoxItem item in cbo.Items)
            {
                if (string.Equals(item.Content?.ToString(), letter, StringComparison.OrdinalIgnoreCase))
                {
                    item.IsSelected = true;
                    break;
                }
            }
        }

        private string GetSelectedDriveLetter(ComboBox cbo, string fallback)
        {
            string val = fallback;
            Dispatcher.Invoke(() =>
            {
                if (cbo.SelectedItem is ComboBoxItem item && !string.IsNullOrWhiteSpace(item.Content?.ToString()))
                {
                    val = item.Content.ToString()!.Trim();
                }
            });
            return val;
        }

        private void PopulateServerFields()
        {
            TxtServerHost.Text = _serverSettings.Host;
            TxtServerUser.Text = _serverSettings.Username;
            TxtServerPort.Text = _serverSettings.SshPort.ToString();
            TxtServerDestRoot.Text = _serverSettings.DestinationRoot;
            TxtServerContainerSizeGb.Text = _serverSettings.ContainerSizeGb.ToString();
            ChkServerEnabled.IsChecked = _serverSettings.Enabled;
            ChkServerMirror.IsChecked = _serverSettings.MirrorDeletions;
            SelectComboBoxLetter(CboServerDriveLetter, _serverSettings.MountDriveLetter);
            TxtServerIncludes.Text = string.Join(Environment.NewLine, _serverSettings.IncludePaths);
            TxtServerExcludes.Text = string.Join(Environment.NewLine, _serverSettings.ExcludePatterns);
        }

        private void SyncServerFieldsToSettings()
        {
            _serverSettings.Host = TxtServerHost.Text.Trim();
            _serverSettings.Username = TxtServerUser.Text.Trim();
            if (int.TryParse(TxtServerPort.Text.Trim(), out int port) && port > 0 && port <= 65535)
                _serverSettings.SshPort = port;
            _serverSettings.DestinationRoot = TxtServerDestRoot.Text.Trim();
            if (int.TryParse(TxtServerContainerSizeGb.Text.Trim(), out int gb) && gb >= 10 && gb <= 64000)
                _serverSettings.ContainerSizeGb = gb;
            _serverSettings.MountDriveLetter = GetSelectedDriveLetter(CboServerDriveLetter, "Y");
            _serverSettings.Enabled = ChkServerEnabled.IsChecked == true;
            _serverSettings.MirrorDeletions = ChkServerMirror.IsChecked == true;
            _serverSettings.IncludePaths = TxtServerIncludes.Text
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.Trim())
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .ToList();
            _serverSettings.ExcludePatterns = TxtServerExcludes.Text
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.Trim())
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .ToList();
            _serverSettings.Save();
            UpdateDashboardSummary();
        }

        private void UpdateDashboardSummary()
        {
            Dispatcher.Invoke(() =>
            {
                TxtDashHomePath.Text = Path.Combine(TxtDestRoot.Text.Trim(), "BackupDev.vhdx");
                TxtDashServerTitle.Text = $"{_serverSettings.Username}@{_serverSettings.Host}";
                if (_serverSettings.LastBackupUtc.HasValue)
                {
                    var local = _serverSettings.LastBackupUtc.Value.ToLocalTime();
                    TxtDashServerStatus.Text = $"Last backup: {local:g} • {_serverSettings.LastFilesUpdated:N0} updated, {_serverSettings.LastFilesUnchanged:N0} unchanged";
                }
                else
                {
                    TxtDashServerStatus.Text = $"Last backup: {_serverSettings.LastStatus} • Target: {_serverSettings.VhdxFullPath}";
                }
            });
        }

        private void RefreshBackupScopesDisplay()
        {
            var scopes = new List<ScopeDisplayItem>();
            if (GlobalExclusions.SelectedDrives.Count == 0)
            {
                scopes.Add(new ScopeDisplayItem { DisplayText = "No drives selected for backup.", IsDrive = false });
            }
            else
            {
                foreach (var drive in GlobalExclusions.SelectedDrives)
                {
                    string label = "";
                    try { label = new DriveInfo(drive).VolumeLabel; } catch { }
                    string cleanDrive = drive.TrimEnd('\\');
                    string displayName = string.IsNullOrEmpty(label) ? $"Local Disk ({cleanDrive})" : $"{label} ({cleanDrive})";
                    scopes.Add(new ScopeDisplayItem { DisplayText = displayName, IsDrive = true });
                }
            }
            ItemsScopes.ItemsSource = scopes;
        }

        public void InitializeHidden()
        {
            ShowInTaskbar = false;
            Visibility = Visibility.Hidden;
            new WindowInteropHelper(this).EnsureHandle();
            EnsureTrayAndBackgroundServicesInitialized();
        }

        private void MainWindow_Loaded(object sender, RoutedEventArgs e)
        {
            DwmThemeHelper.ClampToWorkArea(this);
            EnsureTrayAndBackgroundServicesInitialized();
        }

        private void EnsureTrayAndBackgroundServicesInitialized()
        {
            if (_backgroundServicesInitialized) return;
            _backgroundServicesInitialized = true;

            try
            {
                _notifyIcon = (H.NotifyIcon.TaskbarIcon)FindResource("NotifyIcon");
                _trayIcon = TrayIconHelper.CreateCrispTrayIcon(this);
                _notifyIcon.Icon = _trayIcon;
                _notifyIcon.TrayMouseDoubleClick += (_, _) => RestoreFromTray();
                _notifyIcon.ForceCreate();
            }
            catch (Exception iconEx)
            {
                AppLogger.Error("TRAY", $"System tray init failed: {iconEx.Message}");
            }

            Task.Run(RefreshTaskSchedulerStatusAsync);
            Task.Run(RefreshAllMountStatuses);

            if (_gdriveEngine != null)
            {
                _ = Task.Run(() => _gdriveEngine.StartAsync());
                _apiQuotaRefreshTimer = new System.Windows.Threading.DispatcherTimer
                {
                    Interval = TimeSpan.FromSeconds(2)
                };
                _apiQuotaRefreshTimer.Tick += (_, _) =>
                {
                    if (IsVisible && _gdriveEngine != null)
                    {
                        UpdateApiQuotaUi(_gdriveEngine.ApiClient.QuotaTracker.GetSnapshot());
                    }
                };
                _apiQuotaRefreshTimer.Start();
            }
        }

        private void RefreshAllMountStatuses()
        {
            string homeVhdx = Path.Combine(Dispatcher.Invoke(() => TxtDestRoot.Text.Trim()), "BackupDev.vhdx");
            string serverVhdx = _serverSettings.VhdxFullPath;

            if (File.Exists(homeVhdx))
            {
                int sizeGb = VhdxManager.GetVhdxVirtualSizeGb(homeVhdx);
                if (sizeGb > 0) Dispatcher.Invoke(() => TxtContainerSizeGb.Text = sizeGb.ToString());
            }
            if (File.Exists(serverVhdx))
            {
                int sizeGb = VhdxManager.GetVhdxVirtualSizeGb(serverVhdx);
                if (sizeGb > 0) Dispatcher.Invoke(() => TxtServerContainerSizeGb.Text = sizeGb.ToString());
            }

            string homeStatus = VhdxManager.CheckVhdxMountStatus(homeVhdx);
            string serverStatus = VhdxManager.CheckVhdxMountStatus(serverVhdx);
            string? homeFs = (homeStatus != "NotMounted" && homeStatus != "Mounted") ? VhdxManager.GetVolumeFileSystem(homeStatus) : null;
            string? serverFs = (serverStatus != "NotMounted" && serverStatus != "Mounted") ? VhdxManager.GetVolumeFileSystem(serverStatus) : null;

            Dispatcher.Invoke(() =>
            {
                UpdateHomeMountUi(homeStatus, homeFs);
                UpdateServerMountUi(serverStatus, serverFs);
            });
        }

        private static string FormatMountBadgeLabel(string status, string? detectedFs)
        {
            if (status == "NotMounted") return "Unmounted";
            if (status == "Mounted") return "Mounted";
            bool hasFs = !string.IsNullOrWhiteSpace(detectedFs) && !string.Equals(detectedFs, "Unknown", StringComparison.OrdinalIgnoreCase);
            return hasFs ? $"Mounted ({status} • {detectedFs})" : $"Mounted ({status})";
        }

        private void UpdateGlobalFsBadge()
        {
            if (TxtFsBadge == null) return;
            if (!string.IsNullOrWhiteSpace(_homeDetectedFs) && !string.Equals(_homeDetectedFs, "Unknown", StringComparison.OrdinalIgnoreCase))
            {
                TxtFsBadge.Text = _homeDetectedFs;
            }
            else if (!string.IsNullOrWhiteSpace(_serverDetectedFs) && !string.Equals(_serverDetectedFs, "Unknown", StringComparison.OrdinalIgnoreCase))
            {
                TxtFsBadge.Text = _serverDetectedFs;
            }
            else
            {
                TxtFsBadge.Text = "VHDX";
            }
        }

        private void UpdateHomeMountUi(string status, string? detectedFs = null)
        {
            bool mounted = status != "NotMounted";
            _isVhdxMountedManual = mounted;
            _homeDetectedFs = mounted && !string.IsNullOrWhiteSpace(detectedFs) ? detectedFs : string.Empty;
            string label = FormatMountBadgeLabel(status, detectedFs);
            TxtHomeMountBadge.Text = label;
            TxtHomeMountBadge.Foreground = mounted ? SuccessBrushColor : MutedBrushColor;
            DrawerHomeMountText.Text = $"Home-PC: {label}";
            DrawerHomeMountText.Foreground = mounted ? SuccessBrushColor : MutedBrushColor;
            BtnToggleMount.Content = mounted ? "Eject Drive" : "Mount Drive";
            BtnHomeMountAlt.Content = mounted ? "Eject Home-PC Drive" : "Mount Home-PC Drive";
            UpdateGlobalFsBadge();
        }

        private void UpdateServerMountUi(string status, string? detectedFs = null)
        {
            bool mounted = status != "NotMounted";
            _isServerVhdxMountedManual = mounted;
            _serverDetectedFs = mounted && !string.IsNullOrWhiteSpace(detectedFs) ? detectedFs : string.Empty;
            string label = FormatMountBadgeLabel(status, detectedFs);
            TxtServerMountBadge.Text = label;
            TxtServerMountBadge.Foreground = mounted ? SuccessBrushColor : MutedBrushColor;
            DrawerServerMountText.Text = $"Server: {label}";
            DrawerServerMountText.Foreground = mounted ? SuccessBrushColor : MutedBrushColor;
            BtnDashMountServer.Content = mounted ? "Eject Drive" : "Mount Drive";
            BtnToggleServerMount.Content = mounted ? "Eject Server Drive" : "Mount Server Drive";
            UpdateGlobalFsBadge();
        }

        // =========================================================================
        // WINDOW CLOSING & GUARANTEED DISMOUNT
        // =========================================================================
        private async void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
        {
            if (_isCleanupDone) return;
            if (_isClosingInProgress) { e.Cancel = true; return; }

            // Closing the window always hides silently to the system tray (no toast notifications).
            // Only MenuExit_Click or silent scheduled task completion triggers full application exit.
            if (!_isForceExit)
            {
                e.Cancel = true;
                if (WindowState == WindowState.Normal || WindowState == WindowState.Maximized)
                {
                    _lastNonMinimizedState = WindowState;
                }
                SaveWindowPlacementSettings();
                _ = Dispatcher.InvokeAsync(Hide);
                return;
            }

            e.Cancel = true;
            await PerformForceShutdownAsync();
        }

        private async Task PerformForceShutdownAsync()
        {
            if (_isCleanupDone || _isClosingInProgress) return;
            _isForceExit = true;
            _isClosingInProgress = true;
            AppLogger.Info("APP", $"MainWindow_Closing started (silent={_isSilentMode}, forceExit={_isForceExit}).");

            try { _apiQuotaRefreshTimer?.Stop(); } catch { }
            try { _gdriveEngine?.StopEngine(); } catch { }
            if (_isProcessing || _isVerifying)
            {
                _cts?.Cancel();
            }

            // Safety watchdog (35s so 5-attempt verified dismount has time to complete cleanly)
            var watchdogCts = new CancellationTokenSource();
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(35000, watchdogCts.Token);
                    if (!_isCleanupDone)
                    {
                        AppLogger.Warn("APP", "Shutdown watchdog triggered; forcing final dismount check and process exit.");
                        ForceVerifyAllDismounted();
                        Process.GetCurrentProcess().Kill();
                    }
                }
                catch (OperationCanceledException) { }
                catch { }
            });

            if (IsVisible)
            {
                TxtStatus.Text = "Shutting down...";
                StatusDot.Fill = AccentBrightBrush;
                PrgWaiting.Visibility = Visibility.Visible;
                PrgBar.IsIndeterminate = true;
                TxtProgressDetails.Text = "Verifying ReFS containers are dismounted before exit...";
                TxtProgressDetails.Foreground = AccentBrightBrush;
            }

            await Task.Delay(50);

            if (_isProcessing || _isVerifying)
            {
                int waitCount = 0;
                while ((_isProcessing || _isVerifying) && waitCount < 40)
                {
                    await Task.Delay(100);
                    waitCount++;
                }
            }

            SaveWindowPlacementSettings();
            SyncServerFieldsToSettings();
            SyncGDriveFieldsToSettings();

            await Task.Run(ForceVerifyAllDismounted);

            watchdogCts.Cancel();
            try { _gdriveEngine?.Dispose(); } catch { }
            _notifyIcon?.Dispose();
            _trayIcon?.Dispose();
            _trayIcon = null;
            _isCleanupDone = true;
            AppLogger.Info("APP", "xBackup cleanup complete; exiting cleanly.");
            try { Application.Current.Shutdown(); } catch { }
            Environment.Exit(0);
        }

        private void ForceVerifyAllDismounted()
        {
            string homeDest = Dispatcher.Invoke(() => string.IsNullOrWhiteSpace(TxtDestRoot.Text) ? _destinationRoot : TxtDestRoot.Text.Trim());
            string homeVhdx = Path.Combine(homeDest, "BackupDev.vhdx");
            string serverVhdx = _serverSettings.VhdxFullPath;

            bool homeOk = VhdxManager.DismountVhdxVerified(homeVhdx, "Home-PC", null);
            bool serverOk = VhdxManager.DismountVhdxVerified(serverVhdx, "Server", null);

            AppLogger.Info("DISMOUNT", $"Pre-exit verification complete: Home-PC unmounted={homeOk}, Server unmounted={serverOk}.");
        }

        public void RestoreFromTray()
        {
            if (_isClosingInProgress || _isCleanupDone) return;
            bool restoreMaximized = _lastNonMinimizedState == WindowState.Maximized;
            ShowInTaskbar = true;
            if (restoreMaximized)
            {
                WindowState = WindowState.Maximized;
            }
            else if (WindowState == WindowState.Minimized)
            {
                WindowState = WindowState.Normal;
            }
            Show();
            if (!restoreMaximized)
            {
                WindowState = WindowState.Normal;
                DwmThemeHelper.ClampToWorkArea(this);
            }
            if (_gdriveEngine != null)
            {
                UpdateApiQuotaUi(_gdriveEngine.ApiClient.QuotaTracker.GetSnapshot());
            }
            Activate();
        }

        private void MenuShow_Click(object sender, RoutedEventArgs e) => RestoreFromTray();

        private void MenuSyncGDrive_Click(object sender, RoutedEventArgs e) => TriggerGDriveSyncFromTray();

        private void MenuToggleGDriveWatcher_Click(object sender, RoutedEventArgs e) => BtnGDriveToggleWatcher_Click(sender, e);

        public void TriggerGDriveSyncFromTray()
        {
            if (_gdriveEngine == null || _gdriveEngine.IsSyncing) return;
            _ = Task.Run(() => _gdriveEngine.RunReconcileAsync(forceFullRemoteBootstrap: false, triggerReason: "Tray sync"));
        }

        public void TriggerScheduledRunFromIpc()
        {
            if (_isProcessing || _isVerifying) return;
            ExecuteSilentScheduledBackup(stayInTrayAfter: true);
        }

        private async void MenuExit_Click(object sender, RoutedEventArgs e)
        {
            if (_isProcessing || _isVerifying)
            {
                RestoreFromTray();
                var res = DarkMessageBox.Show(
                    this,
                    "A backup or verification job is actively running.\n\nStop the operation, verify containers are dismounted, and exit?",
                    "Confirm Exit",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning);
                if (res != MessageBoxResult.Yes) return;
            }
            await PerformForceShutdownAsync();
        }

        // =========================================================================
        // SILENT SCHEDULED EXECUTION (HOME-PC + SERVER + VERIFIED DISMOUNT)
        // =========================================================================
        public async void ExecuteSilentScheduledBackup(bool stayInTrayAfter = false)
        {
            AppLogger.Info("SCHEDULE", "=== Midnight silent scheduled backup started ===");
            DeleteCheckpoint();

            _destinationRoot = string.IsNullOrWhiteSpace(TxtDestRoot.Text) ? _destinationRoot : TxtDestRoot.Text.Trim();
            SetUiState(processing: true, statusLabel: "Scheduled Run");

            _cts = new CancellationTokenSource();

            // Single KeepAwakeSession covers the ENTIRE silent run: Home-PC + Server + all dismounts!
            using (var keepAwake = new KeepAwakeSession("Scheduled Midnight Backup"))
            {
                try
                {
                    // 1. Home-PC incremental ReFS snapshot
                    AppLogger.Info("SCHEDULE", "Phase 1/2: Starting Home-PC incremental backup...");
                    await Task.Run(() => RunBackupEngine(_destinationRoot, _cts.Token, checkpoint: null, forceDismountOnFinish: true));

                    // Verify Home-PC is unmounted before proceeding
                    string homeVhdx = Path.Combine(_destinationRoot, "BackupDev.vhdx");
                    bool homeUnmounted = await Task.Run(() => VhdxManager.DismountVhdxVerified(homeVhdx, "Home-PC", null));
                    AppLogger.Info("SCHEDULE", $"Phase 1/2 finished. Home-PC VHDX verified unmounted={homeUnmounted}.");

                    // 2. Server incremental ReFS clone
                    if (_serverSettings.Enabled && !_cts.IsCancellationRequested)
                    {
                        AppLogger.Info("SCHEDULE", "Phase 2/2: Starting Server Backup...");
                        var engine = new ServerBackupEngine();
                        var xRes = await Task.Run(() => engine.RunIncrementalClone(
                            _serverSettings,
                            forceDismountOnFinish: true,
                            _cts.Token,
                            log: (lvl, msg) => AppendLog($"[Server] {msg}", lvl == "ERROR" ? DangerBrushColor : lvl == "WARN" ? AccentBrightBrush : DefaultTextBrush),
                            progress: OnServerProgress));
                        AppLogger.Info("SCHEDULE", $"Phase 2/2 finished. Success={xRes.Success}, Summary='{xRes.Summary}', Server VHDX verified unmounted={xRes.VhdxVerifiedUnmounted}.");
                    }
                    else
                    {
                        AppLogger.Info("SCHEDULE", "Phase 2/2 skipped (Server Backup disabled or cancelled).");
                    }
                }
                catch (OperationCanceledException)
                {
                    AppLogger.Warn("SCHEDULE", "Scheduled backup cancelled.");
                    AppendLog("Scheduled backup cancelled.", AccentBrightBrush);
                }
                catch (Exception ex)
                {
                    AppLogger.Error("SCHEDULE", $"Scheduled backup error: {ex.Message}");
                    AppendLog($"Scheduled backup encountered an error: {ex.Message}", DangerBrushColor);
                }
                finally
                {
                    _cts?.Dispose();
                    _cts = null;
                    SetUiState(processing: false);

                    // Final rock-solid verified dismount check BEFORE releasing KeepAwake and closing!
                    await Task.Run(ForceVerifyAllDismounted);
                    AppLogger.Info("SCHEDULE", "=== Midnight silent scheduled backup finished ===");
                }
            }

            await Task.Delay(500);
            if (!stayInTrayAfter)
            {
                await PerformForceShutdownAsync();
            }
            else
            {
                AppLogger.Info("SCHEDULE", "Scheduled run complete; staying active in system tray.");
            }
        }

        // =========================================================================
        // UI BUTTON HANDLERS — COMBINED, HOME-PC, SERVER
        // =========================================================================
        private async void BtnRunAll_Click(object sender, RoutedEventArgs e)
        {
            if (_isProcessing || _isVerifying) return;

            _destinationRoot = TxtDestRoot.Text.Trim();
            SyncServerFieldsToSettings();
            SetUiState(processing: true, statusLabel: "Running All");
            RtbLog.Document.Blocks.Clear();
            PrgBar.Value = 0;

            _cts = new CancellationTokenSource();
            using var keepAwake = new KeepAwakeSession("Manual Full Run (Home-PC + Server Backup)");

            try
            {
                AppendLog("Starting full backup cycle (Home-PC + Server Backup)...", AccentBrightBrush);
                await Task.Run(() => RunBackupEngine(_destinationRoot, _cts.Token, checkpoint: null, forceDismountOnFinish: false));

                if (_serverSettings.Enabled && !_cts.IsCancellationRequested)
                {
                    AppendLog("Starting Server Backup...", AccentBrightBrush);
                    var engine = new ServerBackupEngine();
                    await Task.Run(() => engine.RunIncrementalClone(
                        _serverSettings,
                        forceDismountOnFinish: false,
                        _cts.Token,
                        log: (lvl, msg) => AppendLog($"[Server] {msg}", lvl == "ERROR" ? DangerBrushColor : lvl == "WARN" ? AccentBrightBrush : DefaultTextBrush),
                        progress: OnServerProgress));
                }
            }
            catch (OperationCanceledException)
            {
                AppendLog("Backup cycle cancelled by user.", AccentBrightBrush);
            }
            finally
            {
                _cts?.Dispose();
                _cts = null;
                SetUiState(processing: false);
                UpdateDashboardSummary();
                _ = Task.Run(RefreshAllMountStatuses);
            }
        }

        private async void BtnBackup_Click(object sender, RoutedEventArgs e)
        {
            if (_isProcessing || _isVerifying) return;

            _destinationRoot = TxtDestRoot.Text.Trim();
            BackupCheckpoint? checkpoint = LoadCheckpoint();
            bool resume = false;
            if (checkpoint != null && checkpoint.DestinationRoot == _destinationRoot)
            {
                var result = DarkMessageBox.Show(
                    $"An interrupted backup from {checkpoint.Timestamp:g} was found.\nResume from file {checkpoint.CurrentIndex:N0} of {checkpoint.FilesToProcess.Count:N0}?",
                    "Resume Backup?",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question);
                resume = result == MessageBoxResult.Yes;
            }

            if (!resume) { DeleteCheckpoint(); checkpoint = null; }

            SetUiState(processing: true, statusLabel: "Home-PC Active");
            if (!resume) { RtbLog.Document.Blocks.Clear(); PrgBar.Value = 0; }

            _cts = new CancellationTokenSource();
            using var keepAwake = new KeepAwakeSession("Manual Home-PC Backup");

            try
            {
                await Task.Run(() => RunBackupEngine(_destinationRoot, _cts.Token, checkpoint, forceDismountOnFinish: false));
            }
            catch (OperationCanceledException)
            {
                AppendLog("Home-PC backup cancelled by user.", AccentBrightBrush);
            }
            finally
            {
                _cts?.Dispose();
                _cts = null;
                SetUiState(processing: false);
                _ = Task.Run(RefreshAllMountStatuses);
            }
        }

        private async void BtnRunServer_Click(object sender, RoutedEventArgs e)
        {
            if (_isProcessing || _isVerifying) return;

            SyncServerFieldsToSettings();
            SetUiState(processing: true, statusLabel: "Server Backup");
            PrgBar.Value = 0;
            PrgBar.Maximum = 100;
            _cts = new CancellationTokenSource();

            try
            {
                var engine = new ServerBackupEngine();
                var res = await Task.Run(() => engine.RunIncrementalClone(
                    _serverSettings,
                    forceDismountOnFinish: false,
                    _cts.Token,
                    log: (lvl, msg) => AppendLog($"[Server] {msg}", lvl == "ERROR" ? DangerBrushColor : lvl == "WARN" ? AccentBrightBrush : DefaultTextBrush),
                    progress: OnServerProgress));

                AppendLog(res.Success ? $"Server Backup complete: {res.Summary}" : $"Server Backup ended: {res.Summary}",
                    res.Success ? SuccessBrushColor : DangerBrushColor);
            }
            catch (OperationCanceledException)
            {
                AppendLog("Server Backup cancelled by user.", AccentBrightBrush);
            }
            finally
            {
                _cts?.Dispose();
                _cts = null;
                SetUiState(processing: false);
                UpdateDashboardSummary();
                _ = Task.Run(RefreshAllMountStatuses);
            }
        }

        private void OnServerProgress(ServerBackupProgress p)
        {
            Dispatcher.Invoke(() =>
            {
                PrgBar.Maximum = 100;
                PrgBar.Value = Math.Clamp(p.Percent, 0, 100);
                TxtProgressDetails.Text = $"[Server • {p.Stage}] {p.CurrentItem}";
                TxtProgressDetails.Foreground = AccentBrightBrush;
                LblScanned.Text = p.Scanned.ToString("N0");
                LblBackedUp.Text = p.Updated.ToString("N0");
                LblUpToDate.Text = p.Unchanged.ToString("N0");
                LblLocked.Text = p.Errors.ToString("N0");
                LblSavings.Text = ServerBackupEngine.FormatBytes(p.BytesTransferred);
            });
        }

        private async void BtnTestServer_Click(object sender, RoutedEventArgs e)
        {
            SyncServerFieldsToSettings();
            BtnTestServer.IsEnabled = false;
            BtnDashTestServer.IsEnabled = false;
            PrgWaiting.Visibility = Visibility.Visible;
            TxtProgressDetails.Text = $"Testing SSH to {_serverSettings.Username}@{_serverSettings.Host}...";
            try
            {
                var (ok, msg) = await Task.Run(() => ServerBackupEngine.TestConnection(_serverSettings));
                AppendLog($"[Server SSH] {msg}", ok ? SuccessBrushColor : DangerBrushColor);
                DarkMessageBox.Show(msg, ok ? "SSH Connected" : "SSH Connection Failed", MessageBoxButton.OK, ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
            }
            finally
            {
                BtnTestServer.IsEnabled = true;
                BtnDashTestServer.IsEnabled = true;
                PrgWaiting.Visibility = Visibility.Collapsed;
                TxtProgressDetails.Text = "Ready";
            }
        }

        private void BtnSaveServerSettings_Click(object sender, RoutedEventArgs e)
        {
            SyncServerFieldsToSettings();
            AppendLog("Server Backup settings saved.", SuccessBrushColor);
            DarkMessageBox.Show("Server Backup settings have been saved.", "Settings Saved", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        private void BtnBrowseServerDest_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new Microsoft.Win32.OpenFolderDialog
            {
                Title = "Select Server Backup ReFS Container Folder",
                InitialDirectory = Directory.Exists(TxtServerDestRoot.Text) ? TxtServerDestRoot.Text : Environment.GetFolderPath(Environment.SpecialFolder.MyComputer)
            };
            if (dialog.ShowDialog() == true)
            {
                TxtServerDestRoot.Text = dialog.FolderName;
                SyncServerFieldsToSettings();
            }
        }

        private async void BtnToggleServerMount_Click(object sender, RoutedEventArgs e)
        {
            if (_isProcessing || _isVerifying) return;
            SyncServerFieldsToSettings();
            string vhdxPath = _serverSettings.VhdxFullPath;

            BtnToggleServerMount.IsEnabled = false;
            BtnDashMountServer.IsEnabled = false;
            PrgWaiting.Visibility = Visibility.Visible;

            try
            {
                if (!_isServerVhdxMountedManual)
                {
                    if (!File.Exists(vhdxPath))
                    {
                        AppendLog($"Creating Server Backup VHDX container ({_serverSettings.ContainerSizeGb} GB dynamic)...", AccentBrightBrush);
                        string volLabel = string.IsNullOrWhiteSpace(_serverSettings.VolumeLabel) ? "ServerReFS" : _serverSettings.VolumeLabel;
                        string createdFs = await Task.Run(() => VhdxManager.EnsureVhdxExists(vhdxPath, _serverSettings.ContainerSizeGb, _serverSettings.MountDriveLetter, volLabel));
                        AppendLog($"Server Backup container created ({createdFs}).", SuccessBrushColor);
                    }
                    string letter = await Task.Run(() => VhdxManager.MountVhdxAndGetLetter(vhdxPath, _serverSettings.MountDriveLetter));
                    string mountedFs = await Task.Run(() => VhdxManager.GetVolumeFileSystem(letter));
                    UpdateServerMountUi(letter, mountedFs);
                    AppendLog($"Server Backup {mountedFs} container mounted at {letter}", SuccessBrushColor);
                    Process.Start("explorer.exe", letter);
                }
                else
                {
                    AppendLog("Dismounting Server Backup VHDX container...", AccentBrightBrush);
                    bool ok = await Task.Run(() => VhdxManager.DismountVhdxVerified(vhdxPath, "Server Backup", null));
                    UpdateServerMountUi(ok ? "NotMounted" : VhdxManager.CheckVhdxMountStatus(vhdxPath));
                    AppendLog(ok ? "Server Backup VHDX container verified unmounted." : "Warning: Server Backup container may still be attached.", ok ? SuccessBrushColor : DangerBrushColor);
                }
            }
            catch (Exception ex)
            {
                AppendLog($"Server Backup mount/eject error: {ex.Message}", DangerBrushColor);
                DarkMessageBox.Show(ex.Message, "Server Backup Container Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                BtnToggleServerMount.IsEnabled = true;
                BtnDashMountServer.IsEnabled = true;
                PrgWaiting.Visibility = Visibility.Collapsed;
            }
        }

        private async void BtnResizeServerVhdx_Click(object sender, RoutedEventArgs e)
        {
            if (_isProcessing || _isVerifying) return;
            SyncServerFieldsToSettings();
            await ResizeContainerInternal(_serverSettings.VhdxFullPath, _serverSettings.ContainerSizeGb, "Server", _serverSettings.MountDriveLetter, TxtServerContainerSizeGb);
        }

        private void BtnStop_Click(object sender, RoutedEventArgs e)
        {
            if ((_isProcessing || _isVerifying) && _cts != null)
            {
                AppendLog("Stop requested — winding down safely...", AccentBrightBrush);
                PrgWaiting.Visibility = Visibility.Visible;
                _cts.Cancel();
                BtnStop.IsEnabled = false;
            }
        }

        private void BtnBrowseDest_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new Microsoft.Win32.OpenFolderDialog
            {
                Title = "Select Home-PC Backup Destination Folder Root",
                InitialDirectory = Directory.Exists(_destinationRoot) ? _destinationRoot : Environment.GetFolderPath(Environment.SpecialFolder.MyComputer)
            };
            if (dialog.ShowDialog() == true)
            {
                TxtDestRoot.Text = dialog.FolderName;
                _destinationRoot = dialog.FolderName;
                SaveWindowPlacementSettings();
                UpdateDashboardSummary();
                _ = Task.Run(RefreshAllMountStatuses);
            }
        }

        private void BtnConfigureExclusions_Click(object sender, RoutedEventArgs e)
        {
            var settingsWin = new SettingsWindow { Owner = this };
            settingsWin.ShowDialog();
            RefreshBackupScopesDisplay();
        }

        private async void BtnToggleMount_Click(object sender, RoutedEventArgs e)
        {
            if (_isProcessing || _isVerifying) return;
            _destinationRoot = TxtDestRoot.Text.Trim();
            string vhdxPath = Path.Combine(_destinationRoot, "BackupDev.vhdx");

            BtnToggleMount.IsEnabled = false;
            BtnHomeMountAlt.IsEnabled = false;
            PrgWaiting.Visibility = Visibility.Visible;

            try
            {
                if (!_isVhdxMountedManual)
                {
                    if (!File.Exists(vhdxPath))
                    {
                        int gb = GetConfiguredContainerSizeGb();
                        string letterPref = GetSelectedDriveLetter(CboDriveLetter, "X");
                        AppendLog($"Creating Home-PC VHDX container ({gb} GB dynamic)...", AccentBrightBrush);
                        string createdFs = await Task.Run(() => VhdxManager.EnsureVhdxExists(vhdxPath, gb, letterPref, "BackupReFS"));
                        AppendLog($"Home-PC container created ({createdFs}).", SuccessBrushColor);
                    }
                    string letter = await Task.Run(() => VhdxManager.MountVhdxAndGetLetter(vhdxPath, GetSelectedDriveLetter(CboDriveLetter, "X")));
                    string mountedFs = await Task.Run(() => VhdxManager.GetVolumeFileSystem(letter));
                    UpdateHomeMountUi(letter, mountedFs);
                    AppendLog($"Home-PC {mountedFs} container mounted at {letter}", SuccessBrushColor);
                    Process.Start("explorer.exe", letter);
                }
                else
                {
                    AppendLog("Dismounting Home-PC VHDX container...", AccentBrightBrush);
                    bool ok = await Task.Run(() => VhdxManager.DismountVhdxVerified(vhdxPath, "Home-PC", null));
                    UpdateHomeMountUi(ok ? "NotMounted" : VhdxManager.CheckVhdxMountStatus(vhdxPath));
                    AppendLog(ok ? "Home-PC VHDX container verified unmounted." : "Warning: Home-PC container may still be attached.", ok ? SuccessBrushColor : DangerBrushColor);
                }
            }
            catch (Exception ex)
            {
                AppendLog($"Mount/Eject error: {ex.Message}", DangerBrushColor);
                DarkMessageBox.Show(ex.Message, "Container Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                BtnToggleMount.IsEnabled = true;
                BtnHomeMountAlt.IsEnabled = true;
                PrgWaiting.Visibility = Visibility.Collapsed;
            }
        }

        private async void BtnResizeVhdx_Click(object sender, RoutedEventArgs e)
        {
            if (_isProcessing || _isVerifying) return;
            string dest = string.IsNullOrWhiteSpace(TxtDestRoot.Text) ? _destinationRoot : TxtDestRoot.Text.Trim();
            string vhdxPath = Path.Combine(dest, "BackupDev.vhdx");
            int newSizeGb = GetConfiguredContainerSizeGb();
            await ResizeContainerInternal(vhdxPath, newSizeGb, "Home-PC", GetSelectedDriveLetter(CboDriveLetter, "X"), TxtContainerSizeGb);
        }

        private async Task ResizeContainerInternal(string vhdxPath, int newSizeGb, string label, string driveLetter, TextBox sizeBox)
        {
            if (!File.Exists(vhdxPath))
            {
                DarkMessageBox.Show($"No existing VHDX container was found at:\n{vhdxPath}", "Container Not Found", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            int currentGb = await Task.Run(() => VhdxManager.GetVhdxVirtualSizeGb(vhdxPath));
            if (currentGb > 0 && newSizeGb <= currentGb)
            {
                DarkMessageBox.Show($"Desired capacity ({newSizeGb} GB) must be greater than current capacity ({currentGb} GB).", "Expansion Warning", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            var confirm = DarkMessageBox.Show(
                $"Expand {label} container from {currentGb} GB to {newSizeGb} GB?\nAll existing files will be preserved.",
                "Confirm Container Expansion",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            if (confirm != MessageBoxResult.Yes) return;

            SetUiState(processing: true, statusLabel: "Expanding...");
            PrgBar.IsIndeterminate = true;
            TxtProgressDetails.Text = $"Expanding {label} ReFS container from {currentGb} GB to {newSizeGb} GB (dismounting & resizing VHDX)...";
            TxtProgressDetails.Foreground = AccentBrightBrush;
            try
            {
                bool dismounted = await Task.Run(() => VhdxManager.DismountVhdxVerified(vhdxPath, label, null));
                if (!dismounted)
                {
                    throw new IOException($"Failed to verify {label} VHDX dismount before expansion.");
                }
                await Task.Run(() =>
                {
                    Dispatcher.Invoke(() => TxtProgressDetails.Text = $"Resizing {label} VHDX partition to {newSizeGb} GB...");
                    VhdxManager.ExpandVhdx(vhdxPath, newSizeGb);
                });
                int verified = await Task.Run(() => VhdxManager.GetVhdxVirtualSizeGb(vhdxPath));
                if (verified > 0) sizeBox.Text = verified.ToString();
                AppendLog($"{label} container expanded to {newSizeGb} GB.", SuccessBrushColor);
                DarkMessageBox.Show(this, $"{label} container successfully expanded to {newSizeGb} GB!", "Expanded", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                AppendLog($"Container expansion failed: {ex.Message}", DangerBrushColor);
                DarkMessageBox.Show(this, $"Failed to expand container:\n{ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                PrgBar.IsIndeterminate = false;
                TxtProgressDetails.Text = "Ready";
                TxtProgressDetails.Foreground = MutedBrushColor;
                SetUiState(processing: false);
                _ = Task.Run(RefreshAllMountStatuses);
            }
        }

        // =========================================================================
        // SCHEDULER & SETTINGS HANDLERS
        // =========================================================================
        private void RefreshTaskSchedulerStatusAsync()
        {
            bool exists = TaskSchedulerHelper.DoesTaskExist();
            string summary = TaskSchedulerHelper.GetTaskStatusSummary();
            var wakeStatus = TaskSchedulerHelper.GetWakeTimerStatus();
            bool trayExists = TaskSchedulerHelper.DoesLoginTrayTaskExist();
            string traySummary = TaskSchedulerHelper.GetLoginTrayTaskSummary();
            Dispatcher.Invoke(() =>
            {
                BtnScheduleTask.Content = exists ? "Unregister Midnight Task" : "Register Midnight Wake Task";
                TxtSchedulerSummary.Text = summary;
                TxtSchedulerSummary.Foreground = wakeStatus.IsEnabled ? AccentBrightBrush : DangerBrushColor;
                TxtDashScheduleInfo.Text = summary;
                TxtDashScheduleInfo.Foreground = wakeStatus.IsEnabled ? MutedBrushColor : AccentBrightBrush;
                BtnEnableWakeTimers.Content = wakeStatus.IsEnabled ? "Wake Timers Enabled" : "Enable Windows Wake Timers";
                BtnEnableWakeTimers.IsEnabled = !wakeStatus.IsEnabled;
                BtnToggleTrayAutostart.Content = trayExists ? "Disable Run in Tray at Login" : "Enable Run in Tray at Login";
                TxtTrayAutostartSummary.Text = traySummary;
            });
        }

        private void BtnToggleTrayAutostart_Click(object sender, RoutedEventArgs e)
        {
            if (!TaskSchedulerHelper.IsRunningAsAdmin())
            {
                DarkMessageBox.Show("Administrator privileges are required to manage login autostart tasks.", "Admin Required", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (TaskSchedulerHelper.DoesLoginTrayTaskExist())
            {
                TaskSchedulerHelper.DeleteLoginTrayTask();
                AppendLog("Disabled login system tray autostart task.", AccentBrightBrush);
            }
            else
            {
                bool ok = TaskSchedulerHelper.CreateLoginTrayTask();
                AppendLog(ok ? "Enabled elevated system tray autostart at Windows login (--tray)." : "Failed to enable login tray autostart.", ok ? SuccessBrushColor : DangerBrushColor);
            }
            Task.Run(RefreshTaskSchedulerStatusAsync);
        }

        private void BtnScheduleTask_Click(object sender, RoutedEventArgs e)
        {
            if (TaskSchedulerHelper.DoesTaskExist())
            {
                TaskSchedulerHelper.DeleteBackupTask();
                AppendLog("Unregistered daily midnight scheduled task.", AccentBrightBrush);
            }
            else
            {
                if (!TaskSchedulerHelper.IsRunningAsAdmin())
                {
                    DarkMessageBox.Show("Administrator privileges are required to register scheduled tasks.", "Admin Required", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                bool ok = TaskSchedulerHelper.CreateDailyBackupTask();
                AppendLog(ok ? "Registered daily midnight wake task (6h limit)." : "Failed to register scheduled task.", ok ? SuccessBrushColor : DangerBrushColor);
            }
            Task.Run(RefreshTaskSchedulerStatusAsync);
        }

        private void BtnUpdateTask_Click(object sender, RoutedEventArgs e)
        {
            if (!TaskSchedulerHelper.IsRunningAsAdmin())
            {
                DarkMessageBox.Show("Administrator privileges are required.", "Admin Required", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            bool ok = TaskSchedulerHelper.CreateDailyBackupTask();
            AppendLog(ok ? "Updated daily midnight task with 6-hour limit and WakeToRun." : "Failed to update task.", ok ? SuccessBrushColor : DangerBrushColor);
            Task.Run(RefreshTaskSchedulerStatusAsync);
        }

        private void BtnRefreshTask_Click(object sender, RoutedEventArgs e) => Task.Run(RefreshTaskSchedulerStatusAsync);

        private void BtnEnableWakeTimers_Click(object sender, RoutedEventArgs e)
        {
            if (!TaskSchedulerHelper.IsRunningAsAdmin())
            {
                DarkMessageBox.Show(this, "Administrator privileges are required to modify Windows power wake timer settings.", "Admin Required", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            bool ok = TaskSchedulerHelper.EnableWakeTimersOnActivePlan(out string detail);
            AppendLog(detail, ok ? SuccessBrushColor : DangerBrushColor);
            Task.Run(RefreshTaskSchedulerStatusAsync);
            DarkMessageBox.Show(
                this,
                detail,
                ok ? "Wake Timers Enabled" : "Failed to Enable Wake Timers",
                MessageBoxButton.OK,
                ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
        }

        private void SelectIntegrityCycleComboBox(IntegrityCheckCycle cycle)
        {
            string targetTag = cycle.ToString();
            foreach (ComboBoxItem item in CboIntegrityCycle.Items)
            {
                if (string.Equals(item.Tag?.ToString(), targetTag, StringComparison.OrdinalIgnoreCase))
                {
                    item.IsSelected = true;
                    break;
                }
            }
        }

        private void UpdateIntegrityCycleHint(IntegrityCheckCycle cycle)
        {
            if (TxtIntegrityCycleHint == null) return;
            TxtIntegrityCycleHint.Text = cycle switch
            {
                IntegrityCheckCycle.Daily => "Daily: Runs full SHA-256 verification during every midnight silent backup (once per day; slowest).",
                IntegrityCheckCycle.Weekly => "Weekly: Runs full SHA-256 verification during the midnight silent backup once every 7 days.",
                IntegrityCheckCycle.Monthly => "Monthly: Runs full SHA-256 verification during the midnight silent backup once per month.",
                IntegrityCheckCycle.Yearly => "Yearly: Runs full SHA-256 verification during the midnight silent backup once per year.",
                _ => "Disabled: Midnight runs finish in minutes. You can run SHA-256 verification manually anytime from the Home-PC tab."
            };
        }

        private void CboIntegrityCycle_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isInitializing) return;
            if (CboIntegrityCycle.SelectedItem is ComboBoxItem item &&
                item.Tag is string tag &&
                Enum.TryParse<IntegrityCheckCycle>(tag, ignoreCase: true, out var selectedCycle))
            {
                _integrityCheckCycle = selectedCycle;
                UpdateIntegrityCycleHint(_integrityCheckCycle);
                SaveWindowPlacementSettings();
            }
        }

        private void SelectChangeDetectionComboBox(LocalChangeDetectionMode mode)
        {
            if (CboChangeDetectionMode == null) return;
            string targetTag = mode.ToString();
            foreach (ComboBoxItem item in CboChangeDetectionMode.Items)
            {
                if (string.Equals(item.Tag?.ToString(), targetTag, StringComparison.OrdinalIgnoreCase))
                {
                    item.IsSelected = true;
                    break;
                }
            }
        }

        private void UpdateChangeDetectionHint(LocalChangeDetectionMode mode)
        {
            if (TxtChangeDetectionHint == null) return;
            TxtChangeDetectionHint.Text = mode == LocalChangeDetectionMode.VerifySourceHash
                ? "Strict mode hashes source files with SHA-256 even when size and timestamp match. Detects same-size/timestamp edits at higher CPU/I/O cost."
                : "Fast mode checks file size and modified timestamp; Strict mode hashes source files when metadata matches.";
        }

        private void CboChangeDetectionMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isInitializing) return;
            if (CboChangeDetectionMode.SelectedItem is ComboBoxItem item &&
                item.Tag is string tag &&
                Enum.TryParse<LocalChangeDetectionMode>(tag, ignoreCase: true, out var selectedMode))
            {
                _changeDetectionMode = selectedMode;
                UpdateChangeDetectionHint(_changeDetectionMode);
                SaveWindowPlacementSettings();
            }
        }

        private async void BtnVerifyDismountAll_Click(object sender, RoutedEventArgs e)
        {
            if (_isProcessing || _isVerifying) return;
            BtnVerifyDismountAll.IsEnabled = false;
            PrgWaiting.Visibility = Visibility.Visible;
            try
            {
                await Task.Run(ForceVerifyAllDismounted);
                await Task.Run(RefreshAllMountStatuses);
                AppendLog("Verified all VHDX containers are dismounted.", SuccessBrushColor);
            }
            finally
            {
                BtnVerifyDismountAll.IsEnabled = true;
                PrgWaiting.Visibility = Visibility.Collapsed;
            }
        }

        private void BtnOpenLogsFolder_Click(object sender, RoutedEventArgs e)
        {
            try { Process.Start("explorer.exe", AppLogger.LogDirectory); } catch { }
        }

        private void BtnClearLog_Click(object sender, RoutedEventArgs e) => RtbLog.Document.Blocks.Clear();

        // =========================================================================
        // UI STATE & RESTORE / VERIFY
        // =========================================================================
        private void SetUiState(bool processing, string? statusLabel = null)
        {
            Dispatcher.Invoke(() =>
            {
                _isProcessing = processing;
                BtnRunAll.IsEnabled = !processing;
                BtnBackup.IsEnabled = !processing;
                BtnRunServer.IsEnabled = !processing;
                BtnDashRunServer.IsEnabled = !processing;
                BtnRestore.IsEnabled = !processing;
                BtnVerify.IsEnabled = !processing;
                BtnToggleMount.IsEnabled = !processing;
                BtnHomeMountAlt.IsEnabled = !processing;
                BtnToggleServerMount.IsEnabled = !processing;
                BtnDashMountServer.IsEnabled = !processing;
                BtnResizeVhdx.IsEnabled = !processing;
                BtnResizeServerVhdx.IsEnabled = !processing;
                BtnStop.IsEnabled = processing;
                PrgWaiting.Visibility = processing ? Visibility.Visible : Visibility.Collapsed;
                TxtStatus.Text = processing ? (statusLabel ?? "Active") : "Ready";
                StatusDot.Fill = processing ? AccentBrushColor : SuccessBrushColor;
            });
        }

        private async void BtnRestore_Click(object sender, RoutedEventArgs e)
        {
            if (_isProcessing || _isVerifying) return;

            _destinationRoot = TxtDestRoot.Text.Trim();
            string vhdxPath = Path.Combine(_destinationRoot, "BackupDev.vhdx");

            string mountedDrive;
            try
            {
                AppendLog("Mounting Home-PC VHDX container for restore...", AccentBrightBrush);
                mountedDrive = NormalizeDriveRoot(await Task.Run(() => VhdxManager.MountVhdxAndGetLetter(vhdxPath, GetSelectedDriveLetter(CboDriveLetter, "X"))));
                string restoreFs = await Task.Run(() => VhdxManager.GetVolumeFileSystem(mountedDrive));
                UpdateHomeMountUi(mountedDrive.TrimEnd('\\'), restoreFs);
                await Task.Delay(2500);
            }
            catch (Exception ex)
            {
                AppendLog($"Mount failure: {ex.Message}", DangerBrushColor);
                DarkMessageBox.Show($"Failed to mount backup drive: {ex.Message}", "Mount Error", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            string dbPath = Path.Combine(mountedDrive, "BackupCatalog.db");
            if (!File.Exists(dbPath))
            {
                DarkMessageBox.Show("Backup catalog not found in the storage container.", "Restore Error", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            try
            {
                using var catalog = new BackupCatalog(dbPath);
                var restoreWindow = new RestoreWindow(catalog, mountedDrive) { Owner = this };
                if (restoreWindow.ShowDialog() != true) return;

                var selectedItems = restoreWindow.SelectedNodes.Select(n => (n.FullPath, n.Version!)).ToList();
                SetUiState(processing: true, statusLabel: "Restoring");
                PrgBar.Value = 0;
                _cts = new CancellationTokenSource();

                using var keepAwake = new KeepAwakeSession("Catalog Restore");
                await Task.Run(() => RunCatalogRestoreEngine(mountedDrive, selectedItems, restoreWindow.TargetPath, restoreWindow.FullRestore, restoreWindow.Overwrite, _cts.Token));
            }
            catch (Exception ex)
            {
                AppendLog($"Restore failed: {ex.Message}", DangerBrushColor);
                DarkMessageBox.Show($"Could not initialize restore: {ex.Message}", "Restore Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                _cts?.Dispose();
                _cts = null;
                SetUiState(processing: false);
            }
        }

        private void RunCatalogRestoreEngine(string mountedDrive, List<(string sourcePath, FileVersion version)> filesToRestore, string? targetPath, bool fullRestore, bool overwrite, CancellationToken cancellationToken)
        {
            var restoreErrors = new List<string>();
            try
            {
                mountedDrive = NormalizeDriveRoot(mountedDrive);
                AppendLog($"Initializing Catalog Restore for {filesToRestore.Count:N0} files...", AccentBrightBrush);
                string dbPath = Path.Combine(mountedDrive, "BackupCatalog.db");
                using var catalog = new BackupCatalog(dbPath);
                var engine = new RestoreEngine(catalog, mountedDrive);

                int errorCount = 0;
                engine.RestoreFiles(filesToRestore, targetPath, fullRestore, overwrite, cancellationToken, (file, current, total) =>
                {
                    Dispatcher.Invoke(() =>
                    {
                        CurrentFilePath = file;
                        TxtProgressDetails.Text = $"[{current:N0}/{total:N0}] Restoring: {Path.GetFileName(file)}";
                        TxtProgressDetails.Foreground = AccentBrightBrush;
                        if (current % 100 == 0 || current == total)
                        {
                            PrgBar.Maximum = total;
                            PrgBar.Value = current;
                            LblScanned.Text = total.ToString("N0");
                            LblBackedUp.Text = (current - errorCount).ToString("N0");
                            LblLocked.Text = errorCount.ToString("N0");
                        }
                    });
                }, err => { errorCount++; restoreErrors.Add(err); });

                if (restoreErrors.Count > 0)
                {
                    AppendLog($"Restore finished with {restoreErrors.Count} errors.", AccentBrightBrush);
                    foreach (var err in restoreErrors.Take(50)) AppendLog($"-> {err}", DangerBrushColor);
                }
                else
                {
                    AppendLog("Catalog restore completed successfully.", SuccessBrushColor);
                }
            }
            catch (Exception ex)
            {
                AppendLog($"Restore engine failure: {ex.Message}", DangerBrushColor);
            }
            finally
            {
                Dispatcher.Invoke(() =>
                {
                    TxtProgressDetails.Text = "Restore Operation Finished";
                    CurrentFilePath = null;
                    TxtProgressDetails.Foreground = MutedBrushColor;
                });
            }
        }

        // =========================================================================
        // HOME-PC INCREMENTAL BACKUP ENGINE
        // =========================================================================
        private void RunBackupEngine(string destRoot, CancellationToken cancellationToken, BackupCheckpoint? checkpoint = null, bool forceDismountOnFinish = false)
        {
            string vhdxPath = Path.Combine(destRoot, "BackupDev.vhdx");
            string mountedDrive = string.Empty;
            bool mountedByUs = false;

            long totalScannedCount = checkpoint?.FilesToProcess.Count ?? 0;
            long backedUpCount = checkpoint?.BackedUpCount ?? 0;
            long upToDateCount = checkpoint?.UpToDateCount ?? 0;
            long lockedCount = checkpoint?.LockedCount ?? 0;
            long totalBytesMirrored = checkpoint?.TotalBytesMirrored ?? 0;
            long purgedFilesCount = 0;

            try
            {
                AppendLog(checkpoint == null ? "Initializing Home-PC Incremental Snapshot..." : "Resuming Home-PC Snapshot...", AccentBrightBrush);

                if (!Directory.Exists(destRoot)) Directory.CreateDirectory(destRoot);

                if (!File.Exists(vhdxPath))
                {
                    int initialSizeGb = GetConfiguredContainerSizeGb();
                    string letter = GetSelectedDriveLetter(CboDriveLetter, "X");
                    AppendLog($"Creating Home-PC VHDX container ({initialSizeGb} GB dynamic)...", AccentBrightBrush);
                    string createdFs = VhdxManager.EnsureVhdxExists(vhdxPath, initialSizeGb, letter, "BackupReFS");
                    AppendLog($"Home-PC VHDX container created ({createdFs}).", SuccessBrushColor);
                }

                string preStatus = VhdxManager.CheckVhdxMountStatus(vhdxPath);
                AppendLog("Mounting Home-PC VHDX container...", AccentBrightBrush);
                mountedDrive = NormalizeDriveRoot(VhdxManager.MountVhdxAndGetLetter(vhdxPath, GetSelectedDriveLetter(CboDriveLetter, "X")));
                mountedByUs = (preStatus == "NotMounted");
                string actualFs = VhdxManager.GetVolumeFileSystem(mountedDrive);
                Dispatcher.Invoke(() => UpdateHomeMountUi(mountedDrive.TrimEnd('\\'), actualFs));
                AppendLog($"Home-PC {actualFs} VHDX attached at {mountedDrive} (mountedByUs={mountedByUs})", SuccessBrushColor);

                Thread.Sleep(2000);

                string dbPath = Path.Combine(mountedDrive, "BackupCatalog.db");
                using (var catalog = new BackupCatalog(dbPath))
                {
                    try
                    {
                        var driveInfo = new DriveInfo(mountedDrive);
                        long freeBytes = driveInfo.AvailableFreeSpace;
                        long totalBytes = driveInfo.TotalSize;
                        AppendLog($"Home-PC {actualFs} container space: {FormatBytes(freeBytes)} free of {FormatBytes(totalBytes)}.",
                            freeBytes < 5L * 1024 * 1024 * 1024 ? AccentBrightBrush : MutedBrushColor);

                        if (freeBytes < 5L * 1024 * 1024 * 1024 && freeBytes >= 256L * 1024 * 1024)
                        {
                            AppendLog("WARNING: Home-PC VHDX container is low on free space (< 5 GB). Consider expanding it using 'Grow Container' on the Home-PC tab.", AccentBrightBrush);
                        }
                    }
                    catch { }

                    _errorDetailsReport.Clear();
                    if (checkpoint != null)
                    {
                        AppendLog($"Resumed discovery: {checkpoint.FilesToProcess.Count:N0} files.", SuccessBrushColor);
                    }
                    else
                    {
                        AppendLog($"Scanning Home-PC drives (mode={_changeDetectionMode})...", AccentBrightBrush);
                    }

                    var engine = new LocalBackupEngine();
                    var options = new LocalBackupOptions
                    {
                        BackupRootDirectory = mountedDrive,
                        SourceRoots = [.. GlobalExclusions.SelectedDrives],
                        IsPathIncluded = GlobalExclusions.IsPathIncluded,
                        IsExactPathIncluded = GlobalExclusions.IsExactPathIncluded,
                        HasIncludedChildren = GlobalExclusions.HasIncludedChildren,
                        IsPathExcluded = IsPathExcluded,
                        ChangeDetectionMode = _changeDetectionMode,
                        EnableTransparentCompression = true,
                        RetentionDays = GlobalExclusions.RetentionDays,
                        RunRetentionAfterBackup = true,
                        MinimumFreeSpaceBytes = 256L * 1024 * 1024,
                        ResumedFilesToProcess = checkpoint?.FilesToProcess,
                        ResumedStartIndex = checkpoint?.CurrentIndex ?? 0,
                        InitialBackedUpCount = checkpoint?.BackedUpCount ?? 0,
                        InitialUpToDateCount = checkpoint?.UpToDateCount ?? 0,
                        InitialLockedCount = checkpoint?.LockedCount ?? 0,
                        InitialBytesCopied = checkpoint?.TotalBytesMirrored ?? 0
                    };

                    var result = engine.RunSnapshot(
                        catalog,
                        options,
                        cancellationToken,
                        log: (lvl, msg) => AppendLog(msg, lvl == "ERROR" ? DangerBrushColor : lvl == "WARN" ? AccentBrightBrush : lvl == "INFO" ? MutedBrushColor : DefaultTextBrush),
                        onProgress: p => Dispatcher.Invoke(() =>
                        {
                            if (!string.IsNullOrEmpty(p.StatusOverride))
                            {
                                CurrentFilePath = null;
                                TxtProgressDetails.Text = $"[Home-PC] {p.StatusOverride}";
                                TxtProgressDetails.Foreground = AccentBrightBrush;
                            }
                            else
                            {
                                CurrentFilePath = p.CurrentFile;
                                TxtProgressDetails.Text = $"[Home-PC • {p.CurrentIndex:N0}/{p.TotalFiles:N0}] {Path.GetFileName(p.CurrentFile)}";
                                TxtProgressDetails.Foreground = AccentBrightBrush;
                                PrgBar.Value = p.CurrentIndex;
                            }
                            LblBackedUp.Text = p.BackedUpCount.ToString("N0");
                            LblUpToDate.Text = p.UpToDateCount.ToString("N0");
                            LblLocked.Text = p.LockedCount.ToString("N0");
                            LblSavings.Text = FormatBytes(p.BytesCopied);
                        }),
                        onBeforeCancellationThrow: (idx, files, bu, utd, lck, bytes) =>
                        {
                            if (!_isSilentMode)
                            {
                                SaveCheckpoint(new BackupCheckpoint
                                {
                                    Timestamp = DateTime.Now,
                                    FilesToProcess = files,
                                    CurrentIndex = idx,
                                    DestinationRoot = destRoot,
                                    BackedUpCount = bu,
                                    UpToDateCount = utd,
                                    LockedCount = lck,
                                    TotalBytesMirrored = bytes
                                });
                            }
                        },
                        onDiscoveryComplete: count => Dispatcher.Invoke(() =>
                        {
                            LblScanned.Text = count.ToString("N0");
                            PrgBar.Maximum = Math.Max(1, count);
                        }));

                    totalScannedCount = result.ScannedCount;
                    backedUpCount = result.BackedUpCount;
                    upToDateCount = result.UpToDateCount;
                    lockedCount = result.LockedOrSkippedCount;
                    totalBytesMirrored = result.BytesCopied;
                    purgedFilesCount = result.DeletedCount;
                    _errorDetailsReport.AddRange(result.Errors);

                    if (result.AbortedLowSpace)
                    {
                        AppendLog($"ERROR: Home-PC {actualFs} VHDX container is full (< 256 MB free). Expand it using 'Grow Container' on the Home-PC tab before running another backup.", DangerBrushColor);
                        return;
                    }

                    if (result.AbortedNoFiles)
                    {
                        AppendLog("ERROR: Discovery matched 0 files or selected drives were unavailable — aborted snapshot to prevent false deletions.", DangerBrushColor);
                        return;
                    }

                    DeleteCheckpoint();
                    AppendLog($"Home-PC backup finished: {backedUpCount:N0} copied, {upToDateCount:N0} up-to-date, {purgedFilesCount:N0} deleted.", SuccessBrushColor);

                    if (result.Retention != null)
                    {
                        if (result.Retention.PrunedSnapshotCount > 0 || result.Retention.PromotedVersionsCount > 0)
                        {
                            AppendLog($"Retention complete: retained {result.Retention.RetainedSnapshotCount}, pruned {result.Retention.PrunedSnapshotCount}/{result.Retention.ExpiredSnapshotCount} expired snapshots, promoted {result.Retention.PromotedVersionsCount:N0} versions, reclaimed {FormatBytes(result.Retention.ReclaimedBytes)}.", SuccessBrushColor);
                        }
                        if (!result.Retention.Succeeded)
                        {
                            foreach (var fail in result.Retention.Failures)
                            {
                                AppendLog($"Retention warning: {fail}", DangerBrushColor);
                            }
                        }
                    }

                    if (_isSilentMode && _integrityCheckCycle != IntegrityCheckCycle.Disabled)
                    {
                        CheckAndRunScheduledIntegrity(catalog, mountedDrive, _integrityCheckCycle, cancellationToken);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (SqliteException sqlEx) when (sqlEx.SqliteErrorCode == 13)
            {
                AppendLog("Home-PC engine error: VHDX container ran out of disk space (SQLite full). Expand the container using 'Grow Container' on the Home-PC tab and re-run.", DangerBrushColor);
            }
            catch (Exception ex)
            {
                AppendLog($"Home-PC engine error: {ex.Message}", DangerBrushColor);
            }
            finally
            {
                WriteBackupReport(destRoot, totalScannedCount, backedUpCount, upToDateCount, lockedCount, purgedFilesCount, totalBytesMirrored);

                if (mountedByUs || forceDismountOnFinish)
                {
                    Dispatcher.Invoke(() =>
                    {
                        TxtProgressDetails.Text = "[Home-PC] Dismounting VHDX container...";
                        TxtProgressDetails.Foreground = AccentBrightBrush;
                    });
                    bool ok = VhdxManager.DismountVhdxVerified(
                        vhdxPath,
                        "Home-PC",
                        (msg, isWarn) => AppendLog(msg, isWarn ? DangerBrushColor : SuccessBrushColor));
                    if (!ok)
                    {
                        AppendLog("ERROR: Home-PC VHDX container failed to dismount cleanly.", DangerBrushColor);
                    }
                    Dispatcher.Invoke(() => UpdateHomeMountUi(ok ? "NotMounted" : VhdxManager.CheckVhdxMountStatus(vhdxPath)));
                }
            }
        }

        private void WriteBackupReport(string destRoot, long totalScannedCount, long backedUpCount, long upToDateCount, long lockedCount, long purgedFilesCount, long totalBytesMirrored)
        {
            try
            {
                string historyDir = Path.Combine(destRoot, "BackupHistoryLogs");
                Directory.CreateDirectory(historyDir);
                string logFileName = $"BackupReport_{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.txt";
                string fullLogPath = Path.Combine(historyDir, logFileName);

                using var sw = new StreamWriter(fullLogPath, false, Encoding.UTF8);
                sw.WriteLine("==========================================================================");
                sw.WriteLine("xBACKUP — HOME-PC INCREMENTAL SNAPSHOT REPORT");
                sw.WriteLine($"Timestamp: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
                sw.WriteLine("==========================================================================");
                sw.WriteLine($"Total Files Scanned:               {totalScannedCount:N0}");
                sw.WriteLine($"Successfully Copied (New/Modified) : {backedUpCount:N0}");
                sw.WriteLine($"Up-to-Date (Skipped Unchanged)     : {upToDateCount:N0}");
                sw.WriteLine($"Locked / Bypassed System Files     : {lockedCount:N0}");
                sw.WriteLine($"Files Marked as Deleted            : {purgedFilesCount:N0}");
                sw.WriteLine($"Total Data Streamed This Session   : {FormatBytes(totalBytesMirrored)}");
                sw.WriteLine("==========================================================================");

                if (totalScannedCount == 0)
                {
                    sw.WriteLine();
                    sw.WriteLine("WARNING: 0 files were scanned during this session. Snapshot was aborted to protect backup history.");
                }

                if (_errorDetailsReport.Count > 0)
                {
                    sw.WriteLine();
                    sw.WriteLine("BYPASSED / LOCKED FILES:");
                    foreach (var errItem in _errorDetailsReport) sw.WriteLine(errItem);
                }
            }
            catch { }

            Dispatcher.Invoke(() =>
            {
                TxtProgressDetails.Text = "Operation Finished";
                CurrentFilePath = null;
                TxtProgressDetails.Foreground = MutedBrushColor;
                LblBackedUp.Text = backedUpCount.ToString("N0");
                LblUpToDate.Text = upToDateCount.ToString("N0");
                LblLocked.Text = lockedCount.ToString("N0");
                LblSavings.Text = FormatBytes(totalBytesMirrored);
            });
        }

        private int GetConfiguredContainerSizeGb()
        {
            int size = 200;
            Dispatcher.Invoke(() =>
            {
                if (int.TryParse(TxtContainerSizeGb.Text.Trim(), out int parsed) && parsed >= 10 && parsed <= 64000)
                    size = parsed;
            });
            return size;
        }

        private static string NormalizeDriveRoot(string drive)
        {
            if (string.IsNullOrWhiteSpace(drive)) return drive;
            return drive.EndsWith(Path.DirectorySeparatorChar) ? drive : drive + Path.DirectorySeparatorChar;
        }

        private static string ToLongPath(string path)
        {
            if (string.IsNullOrEmpty(path) || path.StartsWith(@"\\?\", StringComparison.Ordinal)) return path;
            if (path.Length >= 240) return @"\\?\" + path;
            return path;
        }

        private static string CalculateHash(
            string filePath,
            CancellationToken cancellationToken,
            Action<long, long>? onBytesProgress = null)
        {
            const int BufferSize = 1024 * 1024;
            using var stream = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite,
                bufferSize: BufferSize,
                options: FileOptions.SequentialScan);

            long totalLength = stream.CanSeek ? stream.Length : 0;
            bool trackProgress = onBytesProgress != null && totalLength > 4L * 1024 * 1024;
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
            try
            {
                long totalRead = 0;
                Stopwatch? progressSw = trackProgress ? Stopwatch.StartNew() : null;
                int bytesRead;
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    bytesRead = stream.Read(buffer, 0, buffer.Length);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (bytesRead <= 0) break;

                    hasher.AppendData(buffer, 0, bytesRead);
                    totalRead += bytesRead;

                    if (trackProgress && progressSw!.ElapsedMilliseconds >= 150)
                    {
                        progressSw.Restart();
                        onBytesProgress!(totalRead, totalLength);
                    }
                }

                return Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        private async void BtnVerify_Click(object sender, RoutedEventArgs e)
        {
            if (_isSilentMode) return;
            if (_isVerifying)
            {
                _cts?.Cancel();
                BtnVerify.IsEnabled = false;
                return;
            }
            if (_isProcessing) return;

            string destRoot = TxtDestRoot.Text.Trim();
            string vhdxPath = Path.Combine(destRoot, "BackupDev.vhdx");
            if (!File.Exists(vhdxPath))
            {
                DarkMessageBox.Show($"Backup container not found at:\n{vhdxPath}", "Container Missing", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            _isVerifying = true;
            SetUiState(processing: true, statusLabel: "Verifying");
            BtnVerify.IsEnabled = true;
            BtnVerify.Content = "Stop Verification";
            _cts = new CancellationTokenSource();

            bool mountedByUs = false;
            using var keepAwake = new KeepAwakeSession("Integrity Verification");

            try
            {
                await Task.Run(() =>
                {
                    string preStatus = VhdxManager.CheckVhdxMountStatus(vhdxPath);
                    string mountedDrive = NormalizeDriveRoot(VhdxManager.MountVhdxAndGetLetter(vhdxPath, GetSelectedDriveLetter(CboDriveLetter, "X")));
                    mountedByUs = (preStatus == "NotMounted");
                    Thread.Sleep(1500);

                    string dbPath = Path.Combine(mountedDrive, "BackupCatalog.db");
                    if (!File.Exists(dbPath))
                    {
                        AppendLog("Catalog database not found inside container.", DangerBrushColor);
                        return;
                    }

                    using var catalog = new BackupCatalog(dbPath);
                    int corruptCount = PerformIntegrityCheckInternal(catalog, mountedDrive, _cts.Token);
                    catalog.SetMetadata("LastIntegrityCheckUtc", DateTime.UtcNow.ToString("O"));
                    AppendLog(corruptCount == 0
                        ? "Integrity Check Complete: 0 corrupted files detected."
                        : $"Integrity Check Complete: {corruptCount} corrupted files marked for re-sync.",
                        corruptCount == 0 ? SuccessBrushColor : DangerBrushColor);
                }, _cts.Token);
            }
            catch (OperationCanceledException)
            {
                AppendLog("Integrity verification cancelled.", AccentBrightBrush);
            }
            catch (Exception ex)
            {
                AppendLog($"Verification failed: {ex.Message}", DangerBrushColor);
            }
            finally
            {
                if (mountedByUs)
                {
                    await Task.Run(() => VhdxManager.DismountVhdxVerified(vhdxPath, "Home-PC", null));
                }
                _isVerifying = false;
                BtnVerify.Content = "Verify Integrity (SHA-256)";
                SetUiState(processing: false);
                TxtProgressDetails.Text = "Ready";
                CurrentFilePath = null;
                TxtProgressDetails.Foreground = MutedBrushColor;
                _cts?.Dispose();
                _cts = null;
                _ = Task.Run(RefreshAllMountStatuses);
            }
        }

        private static bool IsIntegrityCheckDue(IntegrityCheckCycle cycle, DateTime lastCheckUtc, DateTime nowUtc)
        {
            if (cycle == IntegrityCheckCycle.Disabled) return false;
            if (lastCheckUtc == DateTime.MinValue) return true;

            DateTime lastLocalDate = lastCheckUtc.ToLocalTime().Date;
            DateTime nowLocalDate = nowUtc.ToLocalTime().Date;

            return cycle switch
            {
                IntegrityCheckCycle.Daily => nowLocalDate >= lastLocalDate.AddDays(1),
                IntegrityCheckCycle.Weekly => nowLocalDate >= lastLocalDate.AddDays(7),
                IntegrityCheckCycle.Monthly => nowLocalDate >= lastLocalDate.AddMonths(1),
                IntegrityCheckCycle.Yearly => nowLocalDate >= lastLocalDate.AddYears(1),
                _ => false
            };
        }

        private void CheckAndRunScheduledIntegrity(BackupCatalog catalog, string mountedDrive, IntegrityCheckCycle cycle, CancellationToken cancellationToken)
        {
            try
            {
                string? lastCheckStr = catalog.GetMetadata("LastIntegrityCheckUtc");
                DateTime lastCheckUtc = DateTime.MinValue;
                if (!string.IsNullOrWhiteSpace(lastCheckStr) &&
                    DateTime.TryParse(lastCheckStr, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var parsedUtc))
                {
                    lastCheckUtc = parsedUtc;
                }

                if (IsIntegrityCheckDue(cycle, lastCheckUtc, DateTime.UtcNow))
                {
                    AppendLog($"Automated {cycle} Integrity Check started...", AccentBrightBrush);
                    int corruptCount = PerformIntegrityCheckInternal(catalog, mountedDrive, cancellationToken);
                    catalog.SetMetadata("LastIntegrityCheckUtc", DateTime.UtcNow.ToString("O"));
                    AppendLog($"{cycle} Integrity Check finished ({corruptCount} issues).", corruptCount == 0 ? SuccessBrushColor : AccentBrightBrush);
                }
                else
                {
                    AppLogger.Info("INTEGRITY", $"Skipped {cycle} integrity check (last verified UTC: {lastCheckUtc:O}).");
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                AppendLog($"{cycle} integrity check warning: {ex.Message}", AccentBrightBrush);
            }
        }

        private int PerformIntegrityCheckInternal(BackupCatalog catalog, string mountedDrive, CancellationToken cancellationToken)
        {
            string driveRoot = NormalizeDriveRoot(mountedDrive);
            var files = catalog.GetFilesForIntegrityVerification();
            int total = files.Count;
            if (total == 0) return 0;

            int maxWorkers = Math.Clamp(Environment.ProcessorCount / 2, 2, 4);
            AppLogger.Info("INTEGRITY", $"Starting SHA-256 integrity verification for {total:N0} files ({maxWorkers} workers)...");

            if (!Dispatcher.HasShutdownStarted)
            {
                Dispatcher.BeginInvoke(() =>
                {
                    PrgBar.Maximum = total;
                    PrgBar.Value = 0;
                    CurrentFilePath = null;
                    TxtProgressDetails.Text = $"Verifying [0/{total:N0}] Initializing...";
                    TxtProgressDetails.Foreground = AccentBrightBrush;
                });
            }

            int checkedCount = 0;
            int corruptCount = 0;
            int missingCount = 0;
            int readErrorCount = 0;
            long totalBytesVerified = 0;
            var corruptIds = new ConcurrentBag<int>();
            object progressLock = new();
            var totalSw = Stopwatch.StartNew();
            var uiSw = Stopwatch.StartNew();
            var logSw = Stopwatch.StartNew();

            void ReportUi(string? displayPath, string fileLabel, int currentChecked, long bytesSoFar, bool force = false)
            {
                lock (progressLock)
                {
                    if (!force && uiSw.ElapsedMilliseconds < 150) return;
                    uiSw.Restart();
                }

                double pct = total > 0 ? currentChecked * 100.0 / total : 0;
                double mbPerSec = totalSw.Elapsed.TotalSeconds > 0.2
                    ? (bytesSoFar / (1024.0 * 1024.0)) / totalSw.Elapsed.TotalSeconds
                    : 0;
                string statusText = $"Verifying [{currentChecked:N0}/{total:N0} • {pct:F1}% • {FormatBytes(bytesSoFar)} • {mbPerSec:F1} MB/s] {fileLabel}";

                if (!Dispatcher.HasShutdownStarted)
                {
                    Dispatcher.BeginInvoke(() =>
                    {
                        CurrentFilePath = displayPath;
                        TxtProgressDetails.Text = statusText;
                        TxtProgressDetails.Foreground = AccentBrightBrush;
                        PrgBar.Value = currentChecked;
                    });
                }
            }

            void MaybeLogProgress(int currentChecked, long bytesSoFar, string currentName)
            {
                bool shouldLog = false;
                lock (progressLock)
                {
                    if (logSw.Elapsed.TotalSeconds >= 30)
                    {
                        logSw.Restart();
                        shouldLog = true;
                    }
                }

                if (shouldLog)
                {
                    double pct = total > 0 ? currentChecked * 100.0 / total : 0;
                    double mbPerSec = totalSw.Elapsed.TotalSeconds > 0.2
                        ? (bytesSoFar / (1024.0 * 1024.0)) / totalSw.Elapsed.TotalSeconds
                        : 0;
                    AppLogger.Info("INTEGRITY", $"Progress: {currentChecked:N0}/{total:N0} ({pct:F1}%), {FormatBytes(bytesSoFar)} verified ({mbPerSec:F1} MB/s), current: {currentName}");
                }
            }

            try
            {
                Parallel.ForEach(
                    files,
                    new ParallelOptions
                    {
                        MaxDegreeOfParallelism = maxWorkers,
                        CancellationToken = cancellationToken
                    },
                    item =>
                    {
                        cancellationToken.ThrowIfCancellationRequested();

                        string displayPhysicalPath = Path.Combine(driveRoot, item.BackupPath);
                        string ioPath = ToLongPath(displayPhysicalPath);
                        string fileName = Path.GetFileName(item.BackupPath);

                        if (File.Exists(ioPath))
                        {
                            if (!string.IsNullOrEmpty(item.Hash))
                            {
                                try
                                {
                                    long fileLen = 0;
                                    try { fileLen = new FileInfo(ioPath).Length; } catch { }

                                    if (fileLen >= 16L * 1024 * 1024)
                                    {
                                        ReportUi(
                                            displayPhysicalPath,
                                            $"{fileName} (0 B / {FormatBytes(fileLen)})",
                                            Volatile.Read(ref checkedCount),
                                            Interlocked.Read(ref totalBytesVerified),
                                            force: true);
                                    }

                                    string actualHash = CalculateHash(
                                        ioPath,
                                        cancellationToken,
                                        (read, len) => ReportUi(
                                            displayPhysicalPath,
                                            $"{fileName} ({FormatBytes(read)} / {FormatBytes(len)})",
                                            Volatile.Read(ref checkedCount),
                                            Interlocked.Read(ref totalBytesVerified) + read));

                                    if (fileLen > 0)
                                    {
                                        Interlocked.Add(ref totalBytesVerified, fileLen);
                                    }

                                    if (!string.Equals(actualHash, item.Hash, StringComparison.OrdinalIgnoreCase))
                                    {
                                        AppendLog($"BIT ROT DETECTED: {item.BackupPath}", DangerBrushColor);
                                        corruptIds.Add(item.Id);
                                        Interlocked.Increment(ref corruptCount);
                                    }
                                }
                                catch (OperationCanceledException)
                                {
                                    throw;
                                }
                                catch (Exception ex)
                                {
                                    int errNum = Interlocked.Increment(ref readErrorCount);
                                    if (errNum <= 25)
                                    {
                                        AppLogger.Warn("INTEGRITY", $"Could not read '{item.BackupPath}': {ex.Message}");
                                    }
                                }
                            }
                        }
                        else
                        {
                            corruptIds.Add(item.Id);
                            Interlocked.Increment(ref corruptCount);
                            Interlocked.Increment(ref missingCount);
                        }

                        int done = Interlocked.Increment(ref checkedCount);
                        long verifiedBytes = Interlocked.Read(ref totalBytesVerified);
                        ReportUi(displayPhysicalPath, fileName, done, verifiedBytes, force: done == 1 || done == total);
                        MaybeLogProgress(done, verifiedBytes, fileName);
                    });
            }
            finally
            {
                if (!corruptIds.IsEmpty)
                {
                    catalog.MarkVersionsCorrupted(corruptIds);
                }

                AppLogger.Info(
                    "INTEGRITY",
                    $"Integrity check ended: {checkedCount:N0}/{total:N0} files verified ({FormatBytes(totalBytesVerified)}), {corruptCount:N0} corrupt/missing ({missingCount:N0} missing), {readErrorCount:N0} read errors in {totalSw.Elapsed:hh\\:mm\\:ss}.");
            }

            if (!Dispatcher.HasShutdownStarted)
            {
                Dispatcher.BeginInvoke(() =>
                {
                    PrgBar.Value = total;
                    CurrentFilePath = null;
                    TxtProgressDetails.Text = $"Verified {total:N0} files ({FormatBytes(totalBytesVerified)})";
                });
            }

            return corruptCount;
        }

        // =========================================================================
        // FILE DISCOVERY & HELPERS
        // =========================================================================
        private static bool IsPathExcluded(string fullPath, bool isDirectory = false)
        {
            string lower = fullPath.ToLowerInvariant();
            return GlobalExclusions.IsCustomExcluded(lower) || GlobalExclusions.IsDefaultExcluded(fullPath, isDirectory);
        }

        private static string FormatBytes(long bytes) => ServerBackupEngine.FormatBytes(bytes);

        private void TxtProgressDetails_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (!string.IsNullOrEmpty(_currentFilePath))
            {
                try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{_currentFilePath}\"") { UseShellExecute = true }); } catch { }
            }
        }

        private void AppendLog(string message, Brush color)
        {
            string level = color == DangerBrushColor ? "ERROR" : color == AccentBrightBrush ? "WARN" : "INFO";
            AppLogger.Write(level, "ENGINE", message);

            if (!Dispatcher.HasShutdownStarted)
            {
                Dispatcher.BeginInvoke(() =>
                {
                    Run run = new($"[{DateTime.Now:HH:mm:ss}] {message}\n") { Foreground = color };
                    Paragraph para = new(run) { Margin = new Thickness(0), LineHeight = 16 };
                    RtbLog.Document.Blocks.Add(para);
                    if (RtbLog.Document.Blocks.Count > 1200) RtbLog.Document.Blocks.Remove(RtbLog.Document.Blocks.FirstBlock);
                    LogScrollViewer.ScrollToEnd();
                });
            }
        }

        // =========================================================================
        // GOOGLE DRIVE OFFSITE BACKUP HANDLERS
        // =========================================================================
        private void PopulateGDriveFields()
        {
            TxtGDriveClientId.Text = _gdriveSettings.ClientId;
            TxtGDriveClientSecret.Text = _gdriveSettings.ClientSecret;
            TxtGDriveCredJson.Text = _gdriveSettings.CredentialsJsonPath;
            TxtGDriveApiKey.Text = _gdriveSettings.ApiKey;
            TxtGDriveMaxFileMb.Text = _gdriveSettings.MaxFileSizeMb.ToString();
            TxtGDrivePollMin.Text = Math.Max(0, _gdriveSettings.RemotePollIntervalMinutes).ToString();
            TxtGDriveQuotaWarnPct.Text = _gdriveSettings.QuotaWarningThresholdPercent.ToString();
            TxtGDriveQuotaCritPct.Text = _gdriveSettings.QuotaCriticalThresholdPercent.ToString();
            TxtGDriveExclFolders.Text = _gdriveSettings.ExcludeFolderNames;
            TxtGDriveExclExts.Text = _gdriveSettings.ExcludeExtensions;
            ChkGDriveFollowSymlinks.IsChecked = _gdriveSettings.FollowSymlinks;
            ChkGDriveWatcher.IsChecked = _gdriveSettings.EnableRealtimeWatcher;
            ChkGDriveSkipRemoteNewer.IsChecked = _gdriveSettings.ConflictPolicy == GDriveConflictStrategy.SkipIfRemoteNewer;
            ChkGDriveDeleteRemote.IsChecked = _gdriveSettings.DeleteRemoteOnLocalDelete;
            ChkGDriveDeleteLocal.IsChecked = _gdriveSettings.DeleteLocalOnRemoteDelete;

            string rootName = string.IsNullOrWhiteSpace(_gdriveSettings.DefaultRemoteRootName)
                ? "My Drive"
                : _gdriveSettings.DefaultRemoteRootName;
            TxtGDriveDefaultRoot.Text = $"{rootName} ({_gdriveSettings.DefaultRemoteRootId})";

            foreach (ComboBoxItem item in CboGDriveMode.Items)
            {
                if (string.Equals(item.Tag?.ToString(), _gdriveSettings.Mode.ToString(), StringComparison.OrdinalIgnoreCase))
                {
                    item.IsSelected = true;
                    break;
                }
            }

            _gdriveMappings.Clear();
            foreach (var m in _gdriveSettings.FolderMappings)
            {
                _gdriveMappings.Add(m);
            }
            GDriveMappingList.ItemsSource = _gdriveMappings;
        }

        private void SyncGDriveFieldsToSettings()
        {
            if (TxtGDriveClientId == null) return;

            _gdriveSettings.ClientId = TxtGDriveClientId.Text.Trim();
            _gdriveSettings.ClientSecret = TxtGDriveClientSecret.Text.Trim();
            _gdriveSettings.CredentialsJsonPath = TxtGDriveCredJson.Text.Trim();
            _gdriveSettings.ApiKey = TxtGDriveApiKey.Text.Trim();

            if (int.TryParse(TxtGDriveMaxFileMb.Text.Trim(), out int maxMb) && maxMb >= 0)
                _gdriveSettings.MaxFileSizeMb = maxMb;

            if (int.TryParse(TxtGDrivePollMin.Text.Trim(), out int pollMin) && pollMin >= 0)
                _gdriveSettings.RemotePollIntervalMinutes = Math.Clamp(pollMin, 0, 1440);

            if (int.TryParse(TxtGDriveQuotaWarnPct.Text.Trim(), out int warnPct))
                _gdriveSettings.QuotaWarningThresholdPercent = Math.Clamp(warnPct, 1, 100);

            if (int.TryParse(TxtGDriveQuotaCritPct.Text.Trim(), out int critPct))
                _gdriveSettings.QuotaCriticalThresholdPercent = Math.Clamp(critPct, _gdriveSettings.QuotaWarningThresholdPercent, 100);

            _gdriveSettings.ExcludeFolderNames = TxtGDriveExclFolders.Text.Trim();
            _gdriveSettings.ExcludeExtensions = TxtGDriveExclExts.Text.Trim();
            _gdriveSettings.FollowSymlinks = ChkGDriveFollowSymlinks.IsChecked == true;
            _gdriveSettings.EnableRealtimeWatcher = ChkGDriveWatcher.IsChecked == true;
            _gdriveSettings.ConflictPolicy = ChkGDriveSkipRemoteNewer.IsChecked == true
                ? GDriveConflictStrategy.SkipIfRemoteNewer
                : GDriveConflictStrategy.LocalWins;
            _gdriveSettings.DeleteRemoteOnLocalDelete = ChkGDriveDeleteRemote.IsChecked == true;
            _gdriveSettings.DeleteLocalOnRemoteDelete = ChkGDriveDeleteLocal.IsChecked == true;

            if (CboGDriveMode.SelectedItem is ComboBoxItem modeItem &&
                Enum.TryParse<GDriveSyncMode>(modeItem.Tag?.ToString(), true, out var parsedMode))
            {
                _gdriveSettings.Mode = parsedMode;
            }

            _gdriveSettings.FolderMappings = [.. _gdriveMappings];
            _gdriveSettings.Save();
            _gdriveEngine?.RefreshWatchers();
        }

        private void UpdateApiQuotaUi(DriveQuotaSnapshot aq)
        {
            if (TxtGDriveApiQuotaText == null || PrgGDriveApiQuota == null || TxtGDriveApiQuotaNote == null)
                return;

            double barPct = Math.Clamp(Math.Max(aq.UserUsagePercent, aq.ProjectUsagePercent), 0, 100);
            PrgGDriveApiQuota.Value = barPct;
            string unclassPart = aq.UnclassifiedRequestsInWindow > 0 ? $" • {aq.UnclassifiedRequestsInWindow} unclassified" : string.Empty;
            string pausePart = aq.IsRateLimitPaused ? " • RATE-LIMIT PAUSED" : string.Empty;
            TxtGDriveApiQuotaText.Text =
                $"Estimated API Quota (xBackup-observed, 60s): {aq.ObservedUnitsInWindow:N0} / {aq.UserLimitPerMinute:N0} user units ({aq.UserUsagePercent:F1}%), " +
                $"{aq.ProjectUsagePercent:F1}% project ({aq.ProjectLimitPerMinute:N0}) • {aq.WindowSecondsRemaining}s window{unclassPart}{pausePart}";
            TxtGDriveApiQuotaText.Foreground = aq.AlertLevel == DriveQuotaAlertLevel.Critical || aq.IsRateLimitPaused
                ? DangerBrushColor
                : aq.AlertLevel == DriveQuotaAlertLevel.Warning
                    ? AccentBrightBrush
                    : DefaultTextBrush;

            string rlInfo = aq.LastRateLimitUtc.HasValue
                ? $" Last rate-limit: HTTP {aq.LastRateLimitStatusCode} ({aq.LastRateLimitReason}) at {aq.LastRateLimitUtc.Value.LocalDateTime:T}."
                : string.Empty;
            TxtGDriveApiQuotaNote.Text =
                "Estimate covers xBackup requests only; other apps sharing the same Google Cloud project consume shared project quota. Drive storage / Google AI Pro plans do not increase API quota." + rlInfo;
        }

        private void OnGDriveStatusChanged(GDriveEngineSnapshot snap)
        {
            if (Dispatcher.HasShutdownStarted) return;
            Dispatcher.BeginInvoke(() =>
            {
                string accountLabel = snap.IsConnected
                    ? (string.IsNullOrWhiteSpace(snap.AccountDisplayName) ? snap.AccountEmail : $"{snap.AccountDisplayName} ({snap.AccountEmail})")
                    : "Not connected";

                TxtDashGDriveAccount.Text = accountLabel;
                TxtGDriveAccountTitle.Text = accountLabel;

                TxtDashGDriveBadge.Text = snap.StateLabel;
                TxtGDriveEngineBadge.Text = snap.StateLabel;
                Brush stateBrush = snap.IsOffline ? DangerBrushColor
                    : snap.IsSyncing ? AccentBrightBrush
                    : snap.IsConnected ? SuccessBrushColor
                    : MutedBrushColor;
                TxtDashGDriveBadge.Foreground = stateBrush;
                TxtGDriveEngineBadge.Foreground = stateBrush;

                DrawerGDriveStatusText.Text = $"GDrive: {snap.StateLabel}";
                DrawerGDriveStatusText.Foreground = stateBrush;

                if (snap.QuotaTotalBytes > 0)
                {
                    double pct = Math.Clamp(snap.QuotaUsedBytes * 100.0 / snap.QuotaTotalBytes, 0, 100);
                    PrgGDriveQuota.Value = pct;
                    TxtGDriveQuotaText.Text = $"Storage quota: {GDriveSyncEngine.FormatBytes(snap.QuotaUsedBytes)} / {GDriveSyncEngine.FormatBytes(snap.QuotaTotalBytes)} ({pct:F1}%) • {snap.IndexedRemoteCount:N0} remote items indexed";
                }
                else
                {
                    PrgGDriveQuota.Value = 0;
                    TxtGDriveQuotaText.Text = snap.IsConnected
                        ? $"{GDriveSyncEngine.FormatBytes(snap.QuotaUsedBytes)} used • {snap.IndexedRemoteCount:N0} remote items indexed"
                        : "Storage quota: Connect to inspect";
                }

                if (snap.ApiQuota != null)
                {
                    UpdateApiQuotaUi(snap.ApiQuota);
                }

                string lastWhen = snap.LastSyncUtc.HasValue ? snap.LastSyncUtc.Value.ToLocalTime().ToString("g") : "Never";
                int enabledFolders = _gdriveMappings.Count(m => m.IsEnabled);
                TxtDashGDriveSummary.Text = $"{enabledFolders} folder(s) • Mode: {_gdriveSettings.Mode} • Last: {lastWhen} ({snap.LastSyncSummary})";
                TxtGDriveLastSummary.Text = $"Last sync ({lastWhen}): {snap.LastSyncSummary}";

                string watcherLabel = _gdriveEngine?.IsWatcherPaused == true ? "Resume Watcher" : "Pause Watcher";
                BtnGDriveToggleWatcher.Content = watcherLabel;
                BtnDashToggleGDriveWatcher.Content = watcherLabel;
                if (_notifyIcon?.ContextMenu?.Items.OfType<MenuItem>().FirstOrDefault(m => m.Name == "MenuToggleGDriveWatcher") is { } trayMenuItem)
                {
                    trayMenuItem.Header = _gdriveEngine?.IsWatcherPaused == true ? "Resume Offsite Watcher" : "Pause Offsite Watcher";
                }

                BtnGDriveSyncNow.IsEnabled = !snap.IsSyncing;
                BtnDashSyncGDrive.IsEnabled = !snap.IsSyncing;
                BtnGDriveForceRescan.IsEnabled = !snap.IsSyncing;

                if (snap.IsSyncing && !_isProcessing && !_isVerifying)
                {
                    TxtProgressDetails.Text = $"[GDrive] {snap.StatusDetail}";
                    TxtProgressDetails.Foreground = AccentBrightBrush;
                    PrgBar.IsIndeterminate = snap.IsIndeterminate;
                    if (!snap.IsIndeterminate) PrgBar.Value = snap.ProgressPercent;
                    PrgWaiting.Visibility = Visibility.Visible;
                }
                else if (!snap.IsSyncing && !_isProcessing && !_isVerifying)
                {
                    PrgBar.IsIndeterminate = false;
                    PrgWaiting.Visibility = Visibility.Collapsed;
                    if (TxtProgressDetails.Text.StartsWith("[GDrive]", StringComparison.Ordinal))
                    {
                        TxtProgressDetails.Text = snap.StatusDetail;
                        TxtProgressDetails.Foreground = MutedBrushColor;
                    }
                }
            });
        }

        private void BtnDashConfigureGDrive_Click(object sender, RoutedEventArgs e)
        {
            NavGDrive.IsChecked = true;
        }

        private void BtnOpenGoogleDriveWeb_Click(object sender, RoutedEventArgs e)
        {
            const string url = "https://drive.google.com/drive/my-drive";
            try
            {
                // Delegate URL launch through explorer.exe so the default browser runs non-elevated.
                Process.Start(new ProcessStartInfo("explorer.exe", url) { UseShellExecute = true });
            }
            catch
            {
                try
                {
                    Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
                }
                catch (Exception ex)
                {
                    AppLogger.Error("GDRIVE", $"Failed to open Google Drive in browser: {ex.Message}");
                    DarkMessageBox.Show(this, $"Could not open Google Drive in your default browser:\n{ex.Message}", "Open Browser Failed", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            }
        }

        private void BtnGDriveSyncNow_Click(object sender, RoutedEventArgs e)
        {
            if (_gdriveEngine == null || _gdriveEngine.IsSyncing) return;
            SyncGDriveFieldsToSettings();
            _ = Task.Run(() => _gdriveEngine.RunReconcileAsync(forceFullRemoteBootstrap: false, triggerReason: "Manual Delta Sync"));
        }

        private void BtnGDriveForceRescan_Click(object sender, RoutedEventArgs e)
        {
            if (_gdriveEngine == null || _gdriveEngine.IsSyncing) return;
            var res = DarkMessageBox.Show(
                this,
                "Rebuild the entire local Google Drive MD5 index from scratch?\n\nNormally unnecessary because xBackup uses fast delta tracking, but useful if you reorganized many folders directly on drive.google.com.",
                "Force Full Remote Rescan",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            if (res != MessageBoxResult.Yes) return;

            SyncGDriveFieldsToSettings();
            _ = Task.Run(() => _gdriveEngine.RunReconcileAsync(forceFullRemoteBootstrap: true, triggerReason: "Forced Full Remote Index"));
        }

        private void BtnGDriveToggleWatcher_Click(object sender, RoutedEventArgs e)
        {
            if (_gdriveEngine == null) return;
            _gdriveEngine.SetWatcherPaused(!_gdriveEngine.IsWatcherPaused);
        }

        private void BtnGDriveAdvisor_Click(object sender, RoutedEventArgs e)
        {
            if (_gdriveEngine == null) return;
            var dlg = new OffsiteAdvisorWindow(_gdriveSettings, _gdriveEngine.IndexStore, _gdriveEngine.ApiClient)
            {
                Owner = this
            };
            if (dlg.ShowDialog() == true && dlg.AddedMappings.Count > 0)
            {
                int added = 0;
                foreach (var newMap in dlg.AddedMappings)
                {
                    var existing = _gdriveMappings.FirstOrDefault(m =>
                        string.Equals(m.LocalPath.TrimEnd('\\'), newMap.LocalPath.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase));
                    if (existing != null)
                    {
                        existing.RemoteParentFolderId = newMap.RemoteParentFolderId;
                        existing.RemoteTargetFolderName = newMap.RemoteTargetFolderName;
                        existing.SyncDirectlyIntoParent = newMap.SyncDirectlyIntoParent;
                        existing.RemoteDisplayPath = newMap.RemoteDisplayPath;
                        existing.IsEnabled = true;
                    }
                    else
                    {
                        _gdriveMappings.Add(newMap);
                        added++;
                    }
                }
                SyncGDriveFieldsToSettings();
                AppendLog($"[GDrive] Added {added} folder(s) from Smart Offsite Advisor.", SuccessBrushColor);
                NavGDrive.IsChecked = true;
            }
        }

        private void BtnGDrivePickDefaultRoot_Click(object sender, RoutedEventArgs e)
        {
            if (_gdriveEngine == null) return;
            var picker = new DriveFolderPickerWindow(
                _gdriveEngine.IndexStore,
                _gdriveEngine.ApiClient,
                _gdriveSettings.DefaultRemoteRootId,
                string.Empty,
                syncDirectly: true,
                pickSingleRootOnly: true)
            {
                Owner = this
            };

            if (picker.ShowDialog() == true)
            {
                _gdriveSettings.DefaultRemoteRootId = picker.SelectedParentFolderId;
                _gdriveSettings.DefaultRemoteRootName = picker.ResolvedDisplayPath;
                TxtGDriveDefaultRoot.Text = $"{picker.ResolvedDisplayPath} ({picker.SelectedParentFolderId})";
                _gdriveSettings.Save();
            }
        }

        private void BtnGDriveAddFolder_Click(object sender, RoutedEventArgs e)
        {
            if (_gdriveEngine == null) return;
            var dialog = new Microsoft.Win32.OpenFolderDialog
            {
                Title = "Select Local Folder for Google Drive Offsite Backup"
            };
            if (dialog.ShowDialog() != true) return;

            string localPath = dialog.FolderName;
            if (_gdriveMappings.Any(m => string.Equals(m.LocalPath.TrimEnd('\\'), localPath.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)))
            {
                DarkMessageBox.Show(this, $"Folder is already in your Google Drive list:\n{localPath}", "Already Listed", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            string folderName = Path.GetFileName(localPath.TrimEnd('\\', '/'));
            var picker = new DriveFolderPickerWindow(
                _gdriveEngine.IndexStore,
                _gdriveEngine.ApiClient,
                _gdriveSettings.DefaultRemoteRootId,
                folderName,
                syncDirectly: false)
            {
                Owner = this
            };

            if (picker.ShowDialog() == true)
            {
                _gdriveMappings.Add(new GDriveFolderMapping
                {
                    LocalPath = localPath,
                    DisplayName = folderName,
                    RemoteParentFolderId = picker.SelectedParentFolderId,
                    RemoteTargetFolderName = picker.TargetFolderName,
                    SyncDirectlyIntoParent = picker.SyncDirectlyIntoParent,
                    RemoteDisplayPath = picker.ResolvedDisplayPath,
                    FollowSymlinks = _gdriveSettings.FollowSymlinks,
                    IsEnabled = true
                });
                SyncGDriveFieldsToSettings();
            }
        }

        private void BtnGDriveEditMappingDest_Click(object sender, RoutedEventArgs e)
        {
            if (_gdriveEngine == null || sender is not Button btn || btn.Tag is not GDriveFolderMapping map) return;

            var picker = new DriveFolderPickerWindow(
                _gdriveEngine.IndexStore,
                _gdriveEngine.ApiClient,
                map.GetEffectiveRemoteParentId(_gdriveSettings.DefaultRemoteRootId),
                string.IsNullOrWhiteSpace(map.RemoteTargetFolderName) ? map.DisplayName : map.RemoteTargetFolderName,
                map.SyncDirectlyIntoParent)
            {
                Owner = this
            };

            if (picker.ShowDialog() == true)
            {
                map.RemoteParentFolderId = picker.SelectedParentFolderId;
                map.RemoteTargetFolderName = picker.TargetFolderName;
                map.SyncDirectlyIntoParent = picker.SyncDirectlyIntoParent;
                map.RemoteDisplayPath = picker.ResolvedDisplayPath;
                SyncGDriveFieldsToSettings();
            }
        }

        private void BtnGDriveRemoveMapping_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button btn || btn.Tag is not GDriveFolderMapping map) return;
            _gdriveMappings.Remove(map);
            SyncGDriveFieldsToSettings();
        }

        private void BtnGDriveSaveSettings_Click(object sender, RoutedEventArgs e)
        {
            SyncGDriveFieldsToSettings();
            AppendLog("[GDrive] Offsite settings saved.", SuccessBrushColor);
            DarkMessageBox.Show(this, "Google Drive offsite settings saved.", "Settings Saved", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        private void BtnGDriveBrowseJson_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Title = "Select Google Cloud OAuth Credentials JSON",
                Filter = "JSON files (*.json)|*.json|All files (*.*)|*.*"
            };
            if (dialog.ShowDialog() == true)
            {
                TxtGDriveCredJson.Text = dialog.FileName;
                SyncGDriveFieldsToSettings();
            }
        }

        private async void BtnGDriveConnect_Click(object sender, RoutedEventArgs e)
        {
            if (_gdriveEngine == null) return;
            SyncGDriveFieldsToSettings();
            BtnGDriveConnect.IsEnabled = false;
            try
            {
                var (ok, msg) = await _gdriveEngine.ConnectAsync();
                DarkMessageBox.Show(this, msg, ok ? "Google Drive Connected" : "Connection Failed",
                    MessageBoxButton.OK, ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
                if (ok)
                {
                    _ = Task.Run(() => _gdriveEngine.RunReconcileAsync(forceFullRemoteBootstrap: false, triggerReason: "Initial post-auth sync"));
                }
            }
            finally
            {
                BtnGDriveConnect.IsEnabled = true;
            }
        }

        private void BtnGDriveImportLegacy_Click(object sender, RoutedEventArgs e)
        {
            bool importedLegacy = GDriveSettings.TryMigrateFromLegacyGDriveSync(_gdriveSettings, out string legacyMsg);
            string rcloneMsg = string.Empty;
            bool importedRclone = !importedLegacy && GDriveSettings.TryImportFromRclone(_gdriveSettings, out rcloneMsg);

            if (importedLegacy || importedRclone)
            {
                _gdriveSettings.Save();
                PopulateGDriveFields();
                string msg = importedLegacy ? $"Imported from GDriveSync: {legacyMsg}" : rcloneMsg;
                AppendLog($"[GDrive] {msg}", SuccessBrushColor);
                DarkMessageBox.Show(this, msg, "Credentials Imported", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            else
            {
                DarkMessageBox.Show(this, "No GDriveSync or rclone Google Drive credentials were found on this PC.", "Nothing Found", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }

        private void BtnGDriveSignOut_Click(object sender, RoutedEventArgs e)
        {
            if (_gdriveEngine == null) return;
            var res = DarkMessageBox.Show(
                this,
                "Sign out of Google Drive and clear the local OAuth token and Drive index cache?\n\nYour local and remote files will NOT be deleted.",
                "Confirm Sign Out",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (res != MessageBoxResult.Yes) return;

            _gdriveEngine.SignOut();
            AppendLog("[GDrive] Signed out.", AccentBrightBrush);
        }
    }
}
