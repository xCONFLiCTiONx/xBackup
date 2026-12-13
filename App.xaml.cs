using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Principal;
using System.Threading;
using System.Windows;

namespace xBackup
{
    public partial class App : Application
    {
        private static Mutex? _mutex;
        private static CancellationTokenSource? _pipeCts;

        protected override void OnStartup(StartupEventArgs e)
        {
            bool silentMode = e.Args.Contains("--silent", StringComparer.OrdinalIgnoreCase);
            bool trayMode = e.Args.Contains("--tray", StringComparer.OrdinalIgnoreCase);

            // Ensure the process is running with full Administrator privileges
            // (protects against parent processes setting __COMPAT_LAYER=RunAsInvoker)
            using (var identity = WindowsIdentity.GetCurrent())
            {
                var principal = new WindowsPrincipal(identity);
                if (!principal.IsInRole(WindowsBuiltInRole.Administrator))
                {
                    try
                    {
                        Environment.SetEnvironmentVariable("__COMPAT_LAYER", null);
                        string? exePath = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName;
                        if (!string.IsNullOrEmpty(exePath))
                        {
                            var psi = new ProcessStartInfo
                            {
                                FileName = exePath,
                                Arguments = string.Join(" ", e.Args.Select(a => $"\"{a}\"")),
                                UseShellExecute = true,
                                Verb = "runas"
                            };
                            Process.Start(psi);
                        }
                    }
                    catch (Exception ex)
                    {
                        DarkMessageBox.Show($"xBackup requires Administrator privileges to mount and manage VHDX backup containers.\n\n{ex.Message}", "Administrator Privileges Required", MessageBoxButton.OK, MessageBoxImage.Warning);
                    }
                    Current.Shutdown();
                    return;
                }
            }

            // Enforce Single Instance Configuration with Named Pipe forwarding
            _mutex = new Mutex(true, "SmartPersonalBackupEngineMutexUnique", out bool isNewInstance);
            if (!isNewInstance)
            {
                if (silentMode)
                {
                    SingleInstancePipe.TrySendCommand("RUN_SCHEDULED");
                }
                else if (!trayMode)
                {
                    SingleInstancePipe.TrySendCommand("SHOW");
                }
                Current.Shutdown();
                return;
            }

            AppDomain.CurrentDomain.UnhandledException += (s, args) =>
            {
                var ex = args.ExceptionObject as Exception;
                LogCrash("AppDomain", ex);
                DarkMessageBox.Show($"FATAL APP DOMAIN CRASH: {ex?.Message}\n\nStack Trace:\n{ex?.StackTrace}", "Fatal Exception Caught", MessageBoxButton.OK, MessageBoxImage.Error);
            };

            Current.DispatcherUnhandledException += (s, args) =>
            {
                LogCrash("Dispatcher", args.Exception);
                DarkMessageBox.Show($"FATAL UI DISPATCHER CRASH: {args.Exception.Message}\n\nStack Trace:\n{args.Exception.StackTrace}", "Fatal Exception Caught", MessageBoxButton.OK, MessageBoxImage.Error);
                args.Handled = true;
            };

            EventManager.RegisterClassHandler(
                typeof(FrameworkElement),
                UIElement.GotKeyboardFocusEvent,
                new System.Windows.Input.KeyboardFocusChangedEventHandler((s, _) =>
                {
                    if (s is FrameworkElement fe && fe.FocusVisualStyle != null)
                        fe.FocusVisualStyle = null;
                }),
                handledEventsToo: true);

            base.OnStartup(e);

            AppLogger.Info("APP", $"xBackup starting (silentMode={silentMode}, trayMode={trayMode}, args='{string.Join(" ", e.Args)}').");

            var mainWindow = new MainWindow(silentMode, trayMode);
            Current.MainWindow = mainWindow;

            _pipeCts = new CancellationTokenSource();
            SingleInstancePipe.StartServer(cmd =>
            {
                Current.Dispatcher.InvokeAsync(() =>
                {
                    switch (cmd)
                    {
                        case "SHOW":
                            mainWindow.RestoreFromTray();
                            break;
                        case "RUN_SCHEDULED":
                            mainWindow.TriggerScheduledRunFromIpc();
                            break;
                        case "SYNC_GDRIVE":
                            mainWindow.TriggerGDriveSyncFromTray();
                            break;
                    }
                });
            }, _pipeCts.Token);

            if (!silentMode && !trayMode)
            {
                mainWindow.Show();
            }
            else
            {
                mainWindow.ShowInTaskbar = false;
                mainWindow.Visibility = Visibility.Hidden;
                mainWindow.WindowState = WindowState.Normal;
                mainWindow.Show();
                mainWindow.Hide();
                mainWindow.ShowInTaskbar = true;

                if (silentMode)
                {
                    bool stayInTray = TaskSchedulerHelper.DoesLoginTrayTaskExist();
                    mainWindow.ExecuteSilentScheduledBackup(stayInTrayAfter: stayInTray);
                }
            }
        }

        private static void LogCrash(string source, Exception? ex)
        {
            try
            {
                string appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                string folder = Path.Combine(appData, "SmartBackupEngine");
                Directory.CreateDirectory(folder);
                string logFile = Path.Combine(folder, "crash_log.txt");
                string logEntry = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [{source}] {ex?.Message}\nStack Trace:\n{ex?.StackTrace}\n----------------------------------------\n";
                File.AppendAllText(logFile, logEntry);
            }
            catch { }
        }

        protected override void OnExit(ExitEventArgs e)
        {
            try
            {
                _pipeCts?.Cancel();
                _pipeCts?.Dispose();
                _pipeCts = null;
            }
            catch { }

            if (_mutex != null)
            {
                try { _mutex.ReleaseMutex(); } catch { }
                _mutex.Dispose();
            }
            base.OnExit(e);
        }
    }
}
