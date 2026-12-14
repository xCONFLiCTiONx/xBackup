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
        private XServerSettings _xServerSettings = new();
        private GDriveSettings _gdriveSettings = new();
        private GDriveSyncEngine? _gdriveEngine;
        private readonly ObservableCollection<GDriveFolderMapping> _gdriveMappings = [];
        private bool _isTrayMode = false;
        private WindowState _lastNonMinimizedState = WindowState.Normal;

        private bool _isProcessing = false;
        private bool _isVerifying = false;
        private bool _isVhdxMountedManual = false;
        private bool _isXServerVhdxMountedManual = false;
        private bool _isClosingInProgress = false;
        private bool _isCleanupDone = false;
        private bool _isForceExit = false;
        private bool _isInitializing = true;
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
            _xServerSettings = XServerSettings.Load();
            _gdriveSettings = GDriveSettings.Load();
            _gdriveEngine = new GDriveSyncEngine(_gdriveSettings);
            _gdriveEngine.OnLog += (lvl, msg) => AppendLog($"[GDrive] {msg}", lvl == "ERROR" ? DangerBrushColor : lvl == "WARN" ? AccentBrightBrush : DefaultTextBrush);
            _gdriveEngine.OnStatusChanged += OnGDriveStatusChanged;

            PopulateXServerFields();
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
            XServerView.Visibility = tag == "XServer" ? Visibility.Visible : Visibility.Collapsed;
            GDriveView.Visibility = tag == "GDrive" ? Visibility.Visible : Visibility.Collapsed;
            LogsView.Visibility = tag == "Logs" ? Visibility.Visible : Visibility.Collapsed;
            SettingsView.Visibility = tag == "Settings" ? Visibility.Visible : Visibility.Collapsed;

            switch (tag)
            {
                case "Dashboard":
                    PageTitleText.Text = "Dashboard";
                    PageSubtitleText.Text = "Automated incremental ReFS backups for Home-PC, Server Backup, and Google Drive";
                    break;
                case "HomePc":
                    PageTitleText.Text = "Home-PC Backup";
                    PageSubtitleText.Text = "Local drive scopes, ReFS VHDX container, restore, and integrity checks";
                    break;
                case "XServer":
                    PageTitleText.Text = "Server Backup";
                    PageSubtitleText.Text = "Daily SSH delta mirror onto a dedicated ReFS VHDX container";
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
                if (Visibility == Visibility.Visible && (WindowState == WindowState.Normal || WindowState == WindowState.Maximized))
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
                    IntegrityCheckCycle = _integrityCheckCycle.ToString()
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

        private void PopulateXServerFields()
        {
            TxtXServerHost.Text = _xServerSettings.Host;
            TxtXServerUser.Text = _xServerSettings.Username;
            TxtXServerPort.Text = _xServerSettings.SshPort.ToString();
            TxtXServerDestRoot.Text = _xServerSettings.DestinationRoot;
            TxtXServerContainerSizeGb.Text = _xServerSettings.ContainerSizeGb.ToString();
            ChkXServerEnabled.IsChecked = _xServerSettings.Enabled;
            ChkXServerMirror.IsChecked = _xServerSettings.MirrorDeletions;
            SelectComboBoxLetter(CboXServerDriveLetter, _xServerSettings.MountDriveLetter);
            TxtXServerIncludes.Text = string.Join(Environment.NewLine, _xServerSettings.IncludePaths);
            TxtXServerExcludes.Text = string.Join(Environment.NewLine, _xServerSettings.ExcludePatterns);
        }

        private void SyncXServerFieldsToSettings()
        {
            _xServerSettings.Host = TxtXServerHost.Text.Trim();
            _xServerSettings.Username = TxtXServerUser.Text.Trim();
            if (int.TryParse(TxtXServerPort.Text.Trim(), out int port) && port > 0 && port <= 65535)
                _xServerSettings.SshPort = port;
            _xServerSettings.DestinationRoot = TxtXServerDestRoot.Text.Trim();
            if (int.TryParse(TxtXServerContainerSizeGb.Text.Trim(), out int gb) && gb >= 10 && gb <= 64000)
                _xServerSettings.ContainerSizeGb = gb;
            _xServerSettings.MountDriveLetter = GetSelectedDriveLetter(CboXServerDriveLetter, "Y");
            _xServerSettings.Enabled = ChkXServerEnabled.IsChecked == true;
            _xServerSettings.MirrorDeletions = ChkXServerMirror.IsChecked == true;
            _xServerSettings.IncludePaths = TxtXServerIncludes.Text
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.Trim())
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .ToList();
            _xServerSettings.ExcludePatterns = TxtXServerExcludes.Text
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.Trim())
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .ToList();
            _xServerSettings.Save();
            UpdateDashboardSummary();
        }

        private void UpdateDashboardSummary()
        {
            Dispatcher.Invoke(() =>
            {
                TxtDashHomePath.Text = Path.Combine(TxtDestRoot.Text.Trim(), "BackupDev.vhdx");
                TxtDashXServerTitle.Text = $"{_xServerSettings.Username}@{_xServerSettings.Host}";
                if (_xServerSettings.LastBackupUtc.HasValue)
                {
                    var local = _xServerSettings.LastBackupUtc.Value.ToLocalTime();
                    TxtDashXServerStatus.Text = $"Last backup: {local:g} • {_xServerSettings.LastFilesUpdated:N0} updated, {_xServerSettings.LastFilesUnchanged:N0} unchanged";
                }
                else
                {
                    TxtDashXServerStatus.Text = $"Last backup: {_xServerSettings.LastStatus} • Target: {_xServerSettings.VhdxFullPath}";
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

        private void MainWindow_Loaded(object sender, RoutedEventArgs e)
        {
            DwmThemeHelper.ClampToWorkArea(this);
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
            }
        }

        private void RefreshAllMountStatuses()
        {
            string homeVhdx = Path.Combine(Dispatcher.Invoke(() => TxtDestRoot.Text.Trim()), "BackupDev.vhdx");
            string xServerVhdx = _xServerSettings.VhdxFullPath;

            if (File.Exists(homeVhdx))
            {
                int sizeGb = VhdxManager.GetVhdxVirtualSizeGb(homeVhdx);
                if (sizeGb > 0) Dispatcher.Invoke(() => TxtContainerSizeGb.Text = sizeGb.ToString());
            }
            if (File.Exists(xServerVhdx))
            {
                int sizeGb = VhdxManager.GetVhdxVirtualSizeGb(xServerVhdx);
                if (sizeGb > 0) Dispatcher.Invoke(() => TxtXServerContainerSizeGb.Text = sizeGb.ToString());
            }

            string homeStatus = VhdxManager.CheckVhdxMountStatus(homeVhdx);
            string xServerStatus = VhdxManager.CheckVhdxMountStatus(xServerVhdx);

            Dispatcher.Invoke(() =>
            {
                UpdateHomeMountUi(homeStatus);
                UpdateXServerMountUi(xServerStatus);
            });
        }

        private void UpdateHomeMountUi(string status)
        {
            bool mounted = status != "NotMounted";
            _isVhdxMountedManual = mounted;
            string label = !mounted ? "Unmounted" : (status == "Mounted" ? "Mounted" : $"Mounted ({status})");
            TxtHomeMountBadge.Text = label;
            TxtHomeMountBadge.Foreground = mounted ? SuccessBrushColor : MutedBrushColor;
            DrawerHomeMountText.Text = $"Home-PC: {label}";
            DrawerHomeMountText.Foreground = mounted ? SuccessBrushColor : MutedBrushColor;
            BtnToggleMount.Content = mounted ? "Eject Drive" : "Mount Drive";
            BtnHomeMountAlt.Content = mounted ? "Eject Home-PC Drive" : "Mount Home-PC Drive";
        }

        private void UpdateXServerMountUi(string status)
        {
            bool mounted = status != "NotMounted";
            _isXServerVhdxMountedManual = mounted;
            string label = !mounted ? "Unmounted" : (status == "Mounted" ? "Mounted" : $"Mounted ({status})");
            TxtXServerMountBadge.Text = label;
            TxtXServerMountBadge.Foreground = mounted ? SuccessBrushColor : MutedBrushColor;
            DrawerXServerMountText.Text = $"Server: {label}";
            DrawerXServerMountText.Foreground = mounted ? SuccessBrushColor : MutedBrushColor;
            BtnDashMountXServer.Content = mounted ? "Eject Drive" : "Mount Drive";
            BtnToggleXServerMount.Content = mounted ? "Eject Server Drive" : "Mount Server Drive";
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
            _isClosingInProgress = true;
            AppLogger.Info("APP", $"MainWindow_Closing started (silent={_isSilentMode}, forceExit={_isForceExit}).");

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

            if (Visibility == Visibility.Visible)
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
            SyncXServerFieldsToSettings();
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
            string xServerVhdx = _xServerSettings.VhdxFullPath;

            bool homeOk = VhdxManager.DismountVhdxVerified(homeVhdx, "Home-PC", null);
            bool xServerOk = VhdxManager.DismountVhdxVerified(xServerVhdx, "xServer", null);

            AppLogger.Info("DISMOUNT", $"Pre-exit verification complete: Home-PC unmounted={homeOk}, xServer unmounted={xServerOk}.");
        }

        public void RestoreFromTray()
        {
            if (_isClosingInProgress || _isCleanupDone) return;
            bool restoreMaximized = _lastNonMinimizedState == WindowState.Maximized;
            ShowInTaskbar = true;
            Show();
            if (restoreMaximized)
            {
                WindowState = WindowState.Maximized;
            }
            else
            {
                WindowState = WindowState.Normal;
                DwmThemeHelper.ClampToWorkArea(this);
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

        private void MenuExit_Click(object sender, RoutedEventArgs e)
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
            _isForceExit = true;
            Close();
        }

        // =========================================================================
        // SILENT SCHEDULED EXECUTION (HOME-PC + XSERVER + VERIFIED DISMOUNT)
        // =========================================================================
        public async void ExecuteSilentScheduledBackup(bool stayInTrayAfter = false)
        {
            AppLogger.Info("SCHEDULE", "=== Midnight silent scheduled backup started ===");
            DeleteCheckpoint();

            _destinationRoot = string.IsNullOrWhiteSpace(TxtDestRoot.Text) ? _destinationRoot : TxtDestRoot.Text.Trim();
            SetUiState(processing: true, statusLabel: "Scheduled Run");

            _cts = new CancellationTokenSource();

            // Single KeepAwakeSession covers the ENTIRE silent run: Home-PC + xServer + all dismounts!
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

                    // 2. xServer incremental ReFS clone
                    if (_xServerSettings.Enabled && !_cts.IsCancellationRequested)
                    {
                        AppLogger.Info("SCHEDULE", "Phase 2/2: Starting Server Backup...");
                        var engine = new XServerBackupEngine();
                        var xRes = await Task.Run(() => engine.RunIncrementalClone(
                            _xServerSettings,
                            forceDismountOnFinish: true,
                            _cts.Token,
                            log: (lvl, msg) => AppendLog($"[Server] {msg}", lvl == "ERROR" ? DangerBrushColor : lvl == "WARN" ? AccentBrightBrush : DefaultTextBrush),
                            progress: OnXServerProgress));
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
                _isForceExit = true;
                Close();
            }
            else
            {
                AppLogger.Info("SCHEDULE", "Scheduled run complete; staying active in system tray.");
            }
        }

        // =========================================================================
        // UI BUTTON HANDLERS — COMBINED, HOME-PC, XSERVER
        // =========================================================================
        private async void BtnRunAll_Click(object sender, RoutedEventArgs e)
        {
            if (_isProcessing || _isVerifying) return;

            _destinationRoot = TxtDestRoot.Text.Trim();
            SyncXServerFieldsToSettings();
            SetUiState(processing: true, statusLabel: "Running All");
            RtbLog.Document.Blocks.Clear();
            PrgBar.Value = 0;

            _cts = new CancellationTokenSource();
            using var keepAwake = new KeepAwakeSession("Manual Full Run (Home-PC + Server Backup)");

            try
            {
                AppendLog("Starting full backup cycle (Home-PC + Server Backup)...", AccentBrightBrush);
                await Task.Run(() => RunBackupEngine(_destinationRoot, _cts.Token, checkpoint: null, forceDismountOnFinish: false));

                if (_xServerSettings.Enabled && !_cts.IsCancellationRequested)
                {
                    AppendLog("Starting Server Backup...", AccentBrightBrush);
                    var engine = new XServerBackupEngine();
                    await Task.Run(() => engine.RunIncrementalClone(
                        _xServerSettings,
                        forceDismountOnFinish: false,
                        _cts.Token,
                        log: (lvl, msg) => AppendLog($"[Server] {msg}", lvl == "ERROR" ? DangerBrushColor : lvl == "WARN" ? AccentBrightBrush : DefaultTextBrush),
                        progress: OnXServerProgress));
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

        private async void BtnRunXServer_Click(object sender, RoutedEventArgs e)
        {
            if (_isProcessing || _isVerifying) return;

            SyncXServerFieldsToSettings();
            SetUiState(processing: true, statusLabel: "Server Backup");
            PrgBar.Value = 0;
            PrgBar.Maximum = 100;
            _cts = new CancellationTokenSource();

            try
            {
                var engine = new XServerBackupEngine();
                var res = await Task.Run(() => engine.RunIncrementalClone(
                    _xServerSettings,
                    forceDismountOnFinish: false,
                    _cts.Token,
                    log: (lvl, msg) => AppendLog($"[Server] {msg}", lvl == "ERROR" ? DangerBrushColor : lvl == "WARN" ? AccentBrightBrush : DefaultTextBrush),
                    progress: OnXServerProgress));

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

        private void OnXServerProgress(XServerBackupProgress p)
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
                LblSavings.Text = XServerBackupEngine.FormatBytes(p.BytesTransferred);
            });
        }

        private async void BtnTestXServer_Click(object sender, RoutedEventArgs e)
        {
            SyncXServerFieldsToSettings();
            BtnTestXServer.IsEnabled = false;
            BtnDashTestXServer.IsEnabled = false;
            PrgWaiting.Visibility = Visibility.Visible;
            TxtProgressDetails.Text = $"Testing SSH to {_xServerSettings.Username}@{_xServerSettings.Host}...";
            try
            {
                var (ok, msg) = await Task.Run(() => XServerBackupEngine.TestConnection(_xServerSettings));
                AppendLog($"[xServer SSH] {msg}", ok ? SuccessBrushColor : DangerBrushColor);
                DarkMessageBox.Show(msg, ok ? "SSH Connected" : "SSH Connection Failed", MessageBoxButton.OK, ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
            }
            finally
            {
                BtnTestXServer.IsEnabled = true;
                BtnDashTestXServer.IsEnabled = true;
                PrgWaiting.Visibility = Visibility.Collapsed;
                TxtProgressDetails.Text = "Ready";
            }
        }

        private void BtnSaveXServerSettings_Click(object sender, RoutedEventArgs e)
        {
            SyncXServerFieldsToSettings();
            AppendLog("Server Backup settings saved.", SuccessBrushColor);
            DarkMessageBox.Show("Server Backup settings have been saved.", "Settings Saved", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        private void BtnBrowseXServerDest_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new Microsoft.Win32.OpenFolderDialog
            {
                Title = "Select Server Backup ReFS Container Folder",
                InitialDirectory = Directory.Exists(TxtXServerDestRoot.Text) ? TxtXServerDestRoot.Text : Environment.GetFolderPath(Environment.SpecialFolder.MyComputer)
            };
            if (dialog.ShowDialog() == true)
            {
                TxtXServerDestRoot.Text = dialog.FolderName;
                SyncXServerFieldsToSettings();
            }
        }

        private async void BtnToggleXServerMount_Click(object sender, RoutedEventArgs e)
        {
            if (_isProcessing || _isVerifying) return;
            SyncXServerFieldsToSettings();
            string vhdxPath = _xServerSettings.VhdxFullPath;

            BtnToggleXServerMount.IsEnabled = false;
            BtnDashMountXServer.IsEnabled = false;
            PrgWaiting.Visibility = Visibility.Visible;

            try
            {
                if (!_isXServerVhdxMountedManual)
                {
                    if (!File.Exists(vhdxPath))
                    {
                        AppendLog($"Creating Server Backup ReFS container ({_xServerSettings.ContainerSizeGb} GB dynamic)...", AccentBrightBrush);
                        await Task.Run(() => VhdxManager.EnsureVhdxExists(vhdxPath, _xServerSettings.ContainerSizeGb, _xServerSettings.MountDriveLetter, "xServerReFS"));
                    }
                    string letter = await Task.Run(() => VhdxManager.MountVhdxAndGetLetter(vhdxPath, _xServerSettings.MountDriveLetter));
                    UpdateXServerMountUi(letter);
                    AppendLog($"Server Backup ReFS container mounted at {letter}", SuccessBrushColor);
                    Process.Start("explorer.exe", letter);
                }
                else
                {
                    AppendLog("Dismounting Server Backup ReFS container...", AccentBrightBrush);
                    bool ok = await Task.Run(() => VhdxManager.DismountVhdxVerified(vhdxPath, "Server Backup", null));
                    UpdateXServerMountUi(ok ? "NotMounted" : VhdxManager.CheckVhdxMountStatus(vhdxPath));
                    AppendLog(ok ? "Server Backup ReFS container verified unmounted." : "Warning: Server Backup container may still be attached.", ok ? SuccessBrushColor : DangerBrushColor);
                }
            }
            catch (Exception ex)
            {
                AppendLog($"Server Backup mount/eject error: {ex.Message}", DangerBrushColor);
                DarkMessageBox.Show(ex.Message, "Server Backup Container Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                BtnToggleXServerMount.IsEnabled = true;
                BtnDashMountXServer.IsEnabled = true;
                PrgWaiting.Visibility = Visibility.Collapsed;
            }
        }

        private async void BtnResizeXServerVhdx_Click(object sender, RoutedEventArgs e)
        {
            if (_isProcessing || _isVerifying) return;
            SyncXServerFieldsToSettings();
            await ResizeContainerInternal(_xServerSettings.VhdxFullPath, _xServerSettings.ContainerSizeGb, "xServer", _xServerSettings.MountDriveLetter, TxtXServerContainerSizeGb);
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
                        AppendLog($"Creating Home-PC ReFS container ({gb} GB dynamic)...", AccentBrightBrush);
                        await Task.Run(() => VhdxManager.EnsureVhdxExists(vhdxPath, gb, letterPref, "BackupReFS"));
                    }
                    string letter = await Task.Run(() => VhdxManager.MountVhdxAndGetLetter(vhdxPath, GetSelectedDriveLetter(CboDriveLetter, "X")));
                    UpdateHomeMountUi(letter);
                    AppendLog($"Home-PC ReFS container mounted at {letter}", SuccessBrushColor);
                    Process.Start("explorer.exe", letter);
                }
                else
                {
                    AppendLog("Dismounting Home-PC ReFS container...", AccentBrightBrush);
                    bool ok = await Task.Run(() => VhdxManager.DismountVhdxVerified(vhdxPath, "Home-PC", null));
                    UpdateHomeMountUi(ok ? "NotMounted" : VhdxManager.CheckVhdxMountStatus(vhdxPath));
                    AppendLog(ok ? "Home-PC ReFS container verified unmounted." : "Warning: Home-PC container may still be attached.", ok ? SuccessBrushColor : DangerBrushColor);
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
                await Task.Run(() =>
                {
                    VhdxManager.DismountVhdxVerified(vhdxPath, label, null);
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
                BtnRunXServer.IsEnabled = !processing;
                BtnDashRunXServer.IsEnabled = !processing;
                BtnRestore.IsEnabled = !processing;
                BtnVerify.IsEnabled = !processing;
                BtnToggleMount.IsEnabled = !processing;
                BtnHomeMountAlt.IsEnabled = !processing;
                BtnToggleXServerMount.IsEnabled = !processing;
                BtnDashMountXServer.IsEnabled = !processing;
                BtnResizeVhdx.IsEnabled = !processing;
                BtnResizeXServerVhdx.IsEnabled = !processing;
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
                AppendLog("Mounting Home-PC ReFS container for restore...", AccentBrightBrush);
                mountedDrive = NormalizeDriveRoot(await Task.Run(() => VhdxManager.MountVhdxAndGetLetter(vhdxPath, GetSelectedDriveLetter(CboDriveLetter, "X"))));
                UpdateHomeMountUi(mountedDrive);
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

            List<string> filesToProcess = [];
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
                    AppendLog($"Creating Home-PC ReFS VHDX container ({initialSizeGb} GB dynamic)...", AccentBrightBrush);
                    VhdxManager.EnsureVhdxExists(vhdxPath, initialSizeGb, letter, "BackupReFS");
                    AppendLog("Home-PC VHDX container created.", SuccessBrushColor);
                }

                string preStatus = VhdxManager.CheckVhdxMountStatus(vhdxPath);
                AppendLog("Mounting Home-PC ReFS VHDX container...", AccentBrightBrush);
                mountedDrive = NormalizeDriveRoot(VhdxManager.MountVhdxAndGetLetter(vhdxPath, GetSelectedDriveLetter(CboDriveLetter, "X")));
                mountedByUs = (preStatus == "NotMounted");
                Dispatcher.Invoke(() => UpdateHomeMountUi(mountedDrive));
                AppendLog($"Home-PC VHDX attached at {mountedDrive} (mountedByUs={mountedByUs})", SuccessBrushColor);

                Thread.Sleep(2000);

                string dbPath = Path.Combine(mountedDrive, "BackupCatalog.db");
                using (var catalog = new BackupCatalog(dbPath))
                {
                    // Clean up incomplete/failed snapshot folders FIRST (before any SQLite writes)
                    // so recovery still works even when the VHDX has 0 bytes free.
                    CleanupFailedSnapshots(catalog, mountedDrive);
                    catalog.MarkAbandonedSnapshotsFailed();

                    // Pre-flight container free-space check
                    try
                    {
                        var driveInfo = new DriveInfo(mountedDrive);
                        long freeBytes = driveInfo.AvailableFreeSpace;
                        long totalBytes = driveInfo.TotalSize;
                        AppendLog($"Home-PC ReFS container space: {FormatBytes(freeBytes)} free of {FormatBytes(totalBytes)}.",
                            freeBytes < 5L * 1024 * 1024 * 1024 ? AccentBrightBrush : MutedBrushColor);

                        if (freeBytes < 256L * 1024 * 1024)
                        {
                            AppendLog("ERROR: Home-PC ReFS VHDX container is full (< 256 MB free). Expand it using 'Grow Container' on the Home-PC tab before running another backup.", DangerBrushColor);
                            return;
                        }
                        if (freeBytes < 5L * 1024 * 1024 * 1024)
                        {
                            AppendLog("WARNING: Home-PC ReFS VHDX container is low on free space (< 5 GB). Consider expanding it using 'Grow Container' on the Home-PC tab.", AccentBrightBrush);
                        }
                    }
                    catch { }

                    string nowString = DateTime.Now.ToString("yyyy-MM-dd_HHmmss");
                    string snapshotFolderName = $"Snapshot_{nowString}";
                    string activeSnapshotDir = Path.Combine(mountedDrive, snapshotFolderName);

                    var snapshot = catalog.CreateSnapshot(DateTime.Now);
                    Directory.CreateDirectory(activeSnapshotDir);
                    AppendLog($"Created snapshot folder: {snapshotFolderName}", AccentBrightBrush);

                    _errorDetailsReport.Clear();
                    long totalScannedCount = 0;

                    if (checkpoint != null)
                    {
                        filesToProcess = checkpoint.FilesToProcess;
                        AppendLog($"Resumed discovery: {filesToProcess.Count:N0} files.", SuccessBrushColor);
                    }
                    else
                    {
                        AppendLog("Scanning Home-PC drives...", AccentBrightBrush);
                        foreach (var sourceRoot in new List<string>(GlobalExclusions.SelectedDrives))
                        {
                            if (!Directory.Exists(sourceRoot))
                            {
                                AppendLog($"WARNING: Selected drive '{sourceRoot}' is not available!", DangerBrushColor);
                                continue;
                            }
                            DiscoverFilesRecursively(sourceRoot, filesToProcess, ref totalScannedCount, cancellationToken);
                        }
                        AppendLog($"Discovery complete: {filesToProcess.Count:N0} files matched.", SuccessBrushColor);
                    }

                    if (filesToProcess.Count == 0 && GlobalExclusions.SelectedDrives.Count > 0)
                    {
                        AppendLog("ERROR: Discovery matched 0 files across selected drives — aborting snapshot to prevent false deletions.", DangerBrushColor);
                        catalog.UpdateSnapshotStatus(snapshot.Id, SnapshotStatus.Failed);
                        try { if (Directory.Exists(activeSnapshotDir) && !Directory.EnumerateFileSystemEntries(activeSnapshotDir).Any()) Directory.Delete(activeSnapshotDir); } catch { }
                        return;
                    }

                    Dispatcher.Invoke(() =>
                    {
                        LblScanned.Text = filesToProcess.Count.ToString("N0");
                        PrgBar.Maximum = Math.Max(1, filesToProcess.Count);
                    });

                    int startIndex = checkpoint?.CurrentIndex ?? 0;
                    var seenFilesIds = new HashSet<int>();

                    for (int i = startIndex; i < filesToProcess.Count; i++)
                    {
                        if (cancellationToken.IsCancellationRequested)
                        {
                            if (!_isSilentMode)
                            {
                                SaveCheckpoint(new BackupCheckpoint
                                {
                                    Timestamp = DateTime.Now,
                                    FilesToProcess = filesToProcess,
                                    CurrentIndex = i,
                                    DestinationRoot = destRoot,
                                    BackedUpCount = backedUpCount,
                                    UpToDateCount = upToDateCount,
                                    LockedCount = lockedCount,
                                    TotalBytesMirrored = totalBytesMirrored
                                });
                            }
                            cancellationToken.ThrowIfCancellationRequested();
                        }

                        var file = filesToProcess[i];
                        int currentIndex = i + 1;

                        if (currentIndex % 100 == 0 || currentIndex == filesToProcess.Count)
                        {
                            Dispatcher.Invoke(() =>
                            {
                                CurrentFilePath = file;
                                TxtProgressDetails.Text = $"[Home-PC • {currentIndex:N0}/{filesToProcess.Count:N0}] {Path.GetFileName(file)}";
                                TxtProgressDetails.Foreground = AccentBrightBrush;
                                PrgBar.Value = currentIndex;
                                LblBackedUp.Text = backedUpCount.ToString("N0");
                                LblUpToDate.Text = upToDateCount.ToString("N0");
                                LblLocked.Text = lockedCount.ToString("N0");
                                LblSavings.Text = FormatBytes(totalBytesMirrored);
                            });
                        }

                        FileInfo sourceFi;
                        try
                        {
                            sourceFi = new FileInfo(file);
                            if (!sourceFi.Exists) continue;
                        }
                        catch { lockedCount++; continue; }

                        var catalogFile = catalog.GetOrCreateFile(file);
                        seenFilesIds.Add(catalogFile.Id);
                        var latestVersion = catalog.GetLatestVersion(catalogFile.Id);

                        bool needsCopy = true;
                        ChangeType changeType = ChangeType.New;

                        if (latestVersion != null && latestVersion.ChangeType != ChangeType.Deleted && !latestVersion.IsCorrupted)
                        {
                            bool sizeMatch = latestVersion.Size == sourceFi.Length;
                            bool dateMatch = latestVersion.LastWriteUtc.ToUniversalTime().Ticks == sourceFi.LastWriteTimeUtc.Ticks;
                            if (sizeMatch && dateMatch) needsCopy = false;
                            else changeType = ChangeType.Modified;
                        }

                        if (!needsCopy) { upToDateCount++; continue; }

                        string relativeStructurePath = MapToBackupPath(file);
                        string destFilePath = Path.Combine(activeSnapshotDir, relativeStructurePath);
                        string tempFilePath = destFilePath + ".tmp";

                        try
                        {
                            string? parentDir = Path.GetDirectoryName(destFilePath);
                            if (parentDir != null && !Directory.Exists(parentDir)) Directory.CreateDirectory(parentDir);

                            string hash;
                            using (var sourceStream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                            using (var destStream = new FileStream(tempFilePath, FileMode.Create, FileAccess.Write))
                            using (var sha256 = SHA256.Create())
                            {
                                byte[] buffer = new byte[81920];
                                int bytesRead;
                                long totalRead = 0;
                                while ((bytesRead = sourceStream.Read(buffer, 0, buffer.Length)) > 0)
                                {
                                    sha256.TransformBlock(buffer, 0, bytesRead, buffer, 0);
                                    destStream.Write(buffer, 0, bytesRead);
                                    totalRead += bytesRead;
                                }
                                sha256.TransformFinalBlock(buffer, 0, 0);
                                hash = BitConverter.ToString(sha256.Hash!).Replace("-", "").ToLowerInvariant();
                                if (totalRead != sourceFi.Length) throw new IOException("Copied file size mismatch.");
                            }

                            File.Move(tempFilePath, destFilePath, overwrite: true);
                            File.SetLastWriteTimeUtc(destFilePath, sourceFi.LastWriteTimeUtc);
                            CompressFileTransparently(destFilePath);

                            catalog.AddFileVersion(new FileVersion
                            {
                                FileId = catalogFile.Id,
                                SnapshotId = snapshot.Id,
                                BackupPath = Path.Combine(snapshotFolderName, relativeStructurePath),
                                Size = sourceFi.Length,
                                LastWriteUtc = sourceFi.LastWriteTimeUtc,
                                Hash = hash,
                                ChangeType = changeType
                            });

                            totalBytesMirrored += sourceFi.Length;
                            backedUpCount++;
                        }
                        catch (Exception ex)
                        {
                            try { if (File.Exists(tempFilePath)) File.Delete(tempFilePath); } catch { }
                            lockedCount++;
                            _errorDetailsReport.Add($"-> {file} | Reason: {ex.Message}");
                        }
                    }

                    DeleteCheckpoint();

                    // Deletion tracking
                    if (!Dispatcher.HasShutdownStarted)
                    {
                        Dispatcher.BeginInvoke(() =>
                        {
                            CurrentFilePath = null;
                            TxtProgressDetails.Text = "Tracking deletions...";
                            TxtProgressDetails.Foreground = AccentBrightBrush;
                        });
                    }
                    AppendLog("Tracking deletions...", MutedBrushColor);
                    foreach (var f in catalog.GetAllFiles())
                    {
                        if (!seenFilesIds.Contains(f.Id))
                        {
                            bool inScope = GlobalExclusions.IsPathIncluded(f.SourcePath);
                            if (inScope && !IsPathExcluded(f.SourcePath))
                            {
                                var lastV = catalog.GetLatestVersion(f.Id);
                                if (lastV != null && lastV.ChangeType != ChangeType.Deleted)
                                {
                                    catalog.AddFileVersion(new FileVersion
                                    {
                                        FileId = f.Id,
                                        SnapshotId = snapshot.Id,
                                        ChangeType = ChangeType.Deleted
                                    });
                                    purgedFilesCount++;
                                }
                            }
                        }
                    }

                    catalog.UpdateSnapshotStatus(snapshot.Id, SnapshotStatus.Complete);
                    AppendLog($"Home-PC backup finished: {backedUpCount:N0} copied, {upToDateCount:N0} up-to-date, {purgedFilesCount:N0} deleted.", SuccessBrushColor);

                    // History retention pruning (runs AFTER snapshot is Complete so promoted versions
                    // are moved to the oldest retained Complete snapshot, preserving full point-in-time history)
                    try
                    {
                        var completedSnapshots = catalog.GetCompletedSnapshots()
                            .OrderBy(s => s.Id)
                            .ToList();

                        var expiredSnapshots = completedSnapshots
                            .Where(s => (DateTime.Today - s.SnapshotDate).TotalDays > GlobalExclusions.RetentionDays)
                            .ToList();

                        var retainedSnapshots = completedSnapshots
                            .Where(s => (DateTime.Today - s.SnapshotDate).TotalDays <= GlobalExclusions.RetentionDays)
                            .ToList();

                        int prunedFoldersCount = 0;
                        int promotedFilesCount = 0;

                        if (expiredSnapshots.Count > 0 && retainedSnapshots.Count > 0)
                        {
                            var targetSnap = retainedSnapshots[0];
                            string targetSnapFolderName = $"Snapshot_{targetSnap.SnapshotDate:yyyy-MM-dd_HHmmss}";
                            Directory.CreateDirectory(Path.Combine(mountedDrive, targetSnapFolderName));

                            foreach (var oldSnap in expiredSnapshots)
                            {
                                AppendLog($"Smart-pruning expired snapshot: {oldSnap.SnapshotDate:yyyy-MM-dd HH:mm:ss}", AccentBrightBrush);
                                var candidateFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                                {
                                    $"Snapshot_{oldSnap.SnapshotDate:yyyy-MM-dd_HHmmss}"
                                };

                                var versions = catalog.GetFileVersionsForSnapshot(oldSnap.Id);
                                foreach (var v in versions)
                                {
                                    if (v.ChangeType == ChangeType.Deleted || string.IsNullOrEmpty(v.BackupPath)) continue;

                                    int firstSlash = v.BackupPath.IndexOf(Path.DirectorySeparatorChar);
                                    if (firstSlash == -1) firstSlash = v.BackupPath.IndexOf('/');
                                    if (firstSlash != -1)
                                    {
                                        candidateFolders.Add(v.BackupPath[..firstSlash]);
                                    }

                                    string oldFull = Path.Combine(mountedDrive, v.BackupPath);
                                    if (!File.Exists(oldFull)) continue;

                                    // Preserve any version still needed by the oldest retained snapshot (and any snapshots after it)
                                    if (!v.IsCorrupted && !catalog.HasCompletedVersionBetween(v.FileId, oldSnap.Id, targetSnap.Id))
                                    {
                                        try
                                        {
                                            if (firstSlash != -1)
                                            {
                                                string relativeSubPath = v.BackupPath[(firstSlash + 1)..];
                                                string newRelative = Path.Combine(targetSnapFolderName, relativeSubPath);
                                                string newFull = Path.Combine(mountedDrive, newRelative);
                                                if (!string.Equals(oldFull, newFull, StringComparison.OrdinalIgnoreCase))
                                                {
                                                    string? parent = Path.GetDirectoryName(newFull);
                                                    if (parent != null && !Directory.Exists(parent)) Directory.CreateDirectory(parent);
                                                    File.Move(oldFull, newFull, true);
                                                }
                                                catalog.UpdateVersionLocation(v.Id, targetSnap.Id, newRelative);
                                                promotedFilesCount++;
                                            }
                                        }
                                        catch { }
                                    }
                                }

                                catalog.DeleteSnapshot(oldSnap.Id);

                                // Only delete exact snapshot folders that are no longer referenced by any remaining snapshot
                                foreach (var folderName in candidateFolders)
                                {
                                    if (string.Equals(folderName, targetSnapFolderName, StringComparison.OrdinalIgnoreCase)) continue;
                                    if (catalog.IsFolderReferencedByOtherSnapshots(folderName, oldSnap.Id)) continue;
                                    string dirPath = Path.Combine(mountedDrive, folderName);
                                    if (Directory.Exists(dirPath))
                                    {
                                        try { Directory.Delete(dirPath, true); } catch { }
                                    }
                                }

                                prunedFoldersCount++;
                            }
                        }

                        if (prunedFoldersCount > 0)
                        {
                            AppendLog($"Retention complete: pruned {prunedFoldersCount} snapshots, promoted {promotedFilesCount:N0} files to {retainedSnapshots[0].SnapshotDate:yyyy-MM-dd}.", SuccessBrushColor);
                        }
                    }
                    catch (Exception rentEx)
                    {
                        AppendLog($"Retention warning: {rentEx.Message}", AccentBrightBrush);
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
                AppendLog("Home-PC engine error: ReFS VHDX container ran out of disk space (SQLite full). Expand the container using 'Grow Container' on the Home-PC tab and re-run.", DangerBrushColor);
            }
            catch (Exception ex)
            {
                AppendLog($"Home-PC engine error: {ex.Message}", DangerBrushColor);
            }
            finally
            {
                WriteBackupReport(destRoot, filesToProcess.Count, backedUpCount, upToDateCount, lockedCount, purgedFilesCount, totalBytesMirrored);

                if (mountedByUs || forceDismountOnFinish)
                {
                    bool ok = VhdxManager.DismountVhdxVerified(
                        vhdxPath,
                        "Home-PC",
                        (msg, isWarn) => AppendLog(msg, isWarn ? AccentBrightBrush : SuccessBrushColor));
                    Dispatcher.Invoke(() => UpdateHomeMountUi(ok ? "NotMounted" : VhdxManager.CheckVhdxMountStatus(vhdxPath)));
                }
            }
        }

        private void CleanupFailedSnapshots(BackupCatalog catalog, string mountedDrive)
        {
            try
            {
                var failedSnapshots = catalog.GetFailedSnapshots(includeRunning: true);
                if (failedSnapshots.Count == 0) return;

                int cleanedCount = 0;
                foreach (var failed in failedSnapshots)
                {
                    var candidateFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                    {
                        $"Snapshot_{failed.SnapshotDate:yyyy-MM-dd_HHmmss}"
                    };

                    foreach (var v in catalog.GetFileVersionsForSnapshot(failed.Id))
                    {
                        if (string.IsNullOrEmpty(v.BackupPath)) continue;
                        int firstSlash = v.BackupPath.IndexOf(Path.DirectorySeparatorChar);
                        if (firstSlash == -1) firstSlash = v.BackupPath.IndexOf('/');
                        if (firstSlash > 0)
                        {
                            candidateFolders.Add(v.BackupPath[..firstSlash]);
                        }
                    }

                    // Delete unreferenced snapshot folders BEFORE deleting SQLite rows so disk space
                    // is reclaimed even if the VHDX is completely full (0 bytes free).
                    foreach (var folderName in candidateFolders)
                    {
                        if (catalog.IsFolderReferencedByOtherSnapshots(folderName, failed.Id)) continue;
                        string dirPath = Path.Combine(mountedDrive, folderName);
                        if (Directory.Exists(dirPath))
                        {
                            try { Directory.Delete(dirPath, true); } catch { }
                        }
                    }

                    catalog.DeleteSnapshot(failed.Id);
                    cleanedCount++;
                }

                if (cleanedCount > 0)
                {
                    AppendLog($"Cleaned up {cleanedCount} incomplete/failed snapshot(s) to reclaim container space.", AccentBrightBrush);
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn("CLEANUP", $"Failed-snapshot cleanup warning: {ex.Message}");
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

        private static void CompressFileTransparently(string filePath)
        {
            try
            {
                string ext = Path.GetExtension(filePath).ToLowerInvariant();
                string[] skipExtensions = [".zip", ".7z", ".rar", ".gz", ".iso", ".png", ".jpg", ".jpeg", ".mp4", ".mov", ".mp3", ".exe", ".msi"];
                if (skipExtensions.Contains(ext)) return;

                var psi = new ProcessStartInfo
                {
                    FileName = "compact.exe",
                    Arguments = $"/c /i /exe:lzx \"{filePath}\"",
                    CreateNoWindow = true,
                    UseShellExecute = false
                };
                using var process = Process.Start(psi);
                process?.WaitForExit(15000);
            }
            catch { }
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
        private void DiscoverFilesRecursively(string currentDir, List<string> files, ref long scannedCount, CancellationToken cancellationToken, bool ancestorFullyIncluded = false)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (new DirectoryInfo(currentDir).Attributes.HasFlag(FileAttributes.ReparsePoint)) return;
            }
            catch { return; }

            if (GlobalExclusions.IsDefaultExcluded(currentDir, isDirectory: true)) return;

            bool isFullyIncluded = ancestorFullyIncluded || GlobalExclusions.IsExactPathIncluded(currentDir);
            bool hasIncludedChildren = !isFullyIncluded && GlobalExclusions.HasIncludedChildren(currentDir);

            // Smart scope pruning:
            // - Fully selected folder (isFullyIncluded): all new/existing files & subfolders are auto-included.
            // - Partially selected folder (hasIncludedChildren): only explicitly selected children are traversed;
            //   brand-new sibling files/folders are NOT auto-added.
            // - Unselected folder: skip the entire branch immediately without scanning disk.
            if (!isFullyIncluded && !hasIncludedChildren) return;
            if (isFullyIncluded && GlobalExclusions.IsCustomExcluded(currentDir)) return;

            try
            {
                foreach (var f in Directory.GetFiles(currentDir))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    scannedCount++;
                    try
                    {
                        var fi = new FileInfo(f);
                        if (fi.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                        if (fi.Attributes.HasFlag(FileAttributes.System)) continue;
                    }
                    catch { continue; }

                    bool fileIncluded = isFullyIncluded || GlobalExclusions.IsExactPathIncluded(f);
                    if (fileIncluded && !IsPathExcluded(f, isDirectory: false)) files.Add(f);
                }
            }
            catch (Exception dirEx)
            {
                scannedCount++;
                _errorDetailsReport.Add($"-> Scope Folder Lock: {currentDir} | {dirEx.Message}");
                return;
            }

            try
            {
                foreach (var d in Directory.GetDirectories(currentDir))
                {
                    DiscoverFilesRecursively(d, files, ref scannedCount, cancellationToken, isFullyIncluded);
                }
            }
            catch (Exception subEx)
            {
                _errorDetailsReport.Add($"-> Subfolder Lock: {currentDir} | {subEx.Message}");
            }
        }

        private static bool IsPathExcluded(string fullPath, bool isDirectory = false)
        {
            string lower = fullPath.ToLowerInvariant();
            return GlobalExclusions.IsCustomExcluded(lower) || GlobalExclusions.IsDefaultExcluded(fullPath, isDirectory);
        }

        private static string MapToBackupPath(string fullPath)
        {
            if (fullPath.Length >= 3 && fullPath[1] == ':' && fullPath[2] == '\\')
                return Path.Combine(char.ToUpper(fullPath[0]).ToString(), fullPath[3..]);
            return fullPath;
        }

        private static string FormatBytes(long bytes) => XServerBackupEngine.FormatBytes(bytes);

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
