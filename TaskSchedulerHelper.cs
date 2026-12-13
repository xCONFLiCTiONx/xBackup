using System;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Security.Principal;
using System.Text.RegularExpressions;

namespace xBackup
{
    public sealed record WakeTimerStatus(bool IsEnabled, string ActivePlanName, string SettingLabel, string Detail);

    public static class TaskSchedulerHelper
    {
        public const string TaskName = "SmartPersonalBackupEngine";
        public const string LoginTaskName = "xBackupTrayAutostart";

        public static bool IsRunningAsAdmin()
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }

        public static bool DoesTaskExist()
        {
            try
            {
                var startInfo = new ProcessStartInfo
                {
                    FileName = "schtasks",
                    Arguments = $"/Query /TN \"{TaskName}\"",
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                using var process = Process.Start(startInfo);
                process?.WaitForExit(10000);
                return process?.ExitCode == 0;
            }
            catch
            {
                return false;
            }
        }

        public static string GetTaskStatusSummary()
        {
            var wake = GetWakeTimerStatus();
            string wakeText = wake.IsEnabled
                ? "Wake Timers: Enabled"
                : $"Wake Timers: BLOCKED ({wake.SettingLabel} on {wake.ActivePlanName})";

            try
            {
                string script = $@"
$t = Get-ScheduledTask -TaskName '{TaskName}' -ErrorAction SilentlyContinue;
if (-not $t) {{ Write-Output 'Not registered'; return; }}
$info = Get-ScheduledTaskInfo -TaskName '{TaskName}' -ErrorAction SilentlyContinue;
$limit = $t.Settings.ExecutionTimeLimit;
$next = if ($info -and $info.NextRunTime) {{ $info.NextRunTime.ToString('g') }} else {{ 'N/A' }};
$last = if ($info -and $info.LastRunTime -and $info.LastRunTime.Year -gt 2000) {{ $info.LastRunTime.ToString('g') }} else {{ 'Never' }};
$code = if ($info) {{ $info.LastTaskResult }} else {{ 0 }};
Write-Output ""Active | Next: $next | Last: $last (code $code) | Limit: $limit"";";
                string taskText = VhdxManager.RunPowerShell(script, 15000).Trim();
                return $"{taskText} | {wakeText}";
            }
            catch
            {
                string baseText = DoesTaskExist() ? "Registered (Daily at 12:00 AM)" : "Not registered";
                return $"{baseText} | {wakeText}";
            }
        }

        public static WakeTimerStatus GetWakeTimerStatus()
        {
            try
            {
                var (exitCode, stdout, stderr) = RunPowerCfg("/q SCHEME_CURRENT SUB_SLEEP RTCWAKE");
                if (exitCode != 0 || string.IsNullOrWhiteSpace(stdout))
                {
                    string err = string.IsNullOrWhiteSpace(stderr) ? $"exit {exitCode}" : stderr.Trim();
                    return new WakeTimerStatus(false, "Unknown", "Unknown", $"Unable to query powercfg ({err}).");
                }

                string planName = "Current Plan";
                var planMatch = Regex.Match(stdout, @"Power Scheme GUID:\s*[0-9a-fA-F-]+\s*\((.+?)\)");
                if (planMatch.Success)
                {
                    planName = planMatch.Groups[1].Value.Trim();
                }

                int acIndex = -1;
                var acMatch = Regex.Match(stdout, @"Current AC Power Setting Index:\s*0x([0-9a-fA-F]+)");
                if (acMatch.Success && int.TryParse(acMatch.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int parsed))
                {
                    acIndex = parsed;
                }

                string label = acIndex switch
                {
                    0 => "Disable",
                    1 => "Enable",
                    2 => "Important Wake Timers Only",
                    _ => acIndex >= 0 ? $"Index {acIndex}" : "Unknown"
                };

                bool enabled = acIndex == 1;
                string detail = enabled
                    ? $"Windows Wake Timers are enabled on '{planName}'."
                    : $"Windows Wake Timers are set to '{label}' on '{planName}'. Scheduled tasks cannot wake the PC unless set to 'Enable'.";

                return new WakeTimerStatus(enabled, planName, label, detail);
            }
            catch (Exception ex)
            {
                return new WakeTimerStatus(false, "Unknown", "Unknown", $"Error checking wake timers: {ex.Message}");
            }
        }

        public static bool EnableWakeTimersOnActivePlan(out string detail)
        {
            try
            {
                var (c1, _, e1) = RunPowerCfg("/setacvalueindex SCHEME_CURRENT SUB_SLEEP RTCWAKE 1");
                var (c2, _, e2) = RunPowerCfg("/setdcvalueindex SCHEME_CURRENT SUB_SLEEP RTCWAKE 1");
                var (c3, _, e3) = RunPowerCfg("/setactive SCHEME_CURRENT");

                var status = GetWakeTimerStatus();
                if (c1 == 0 && c2 == 0 && c3 == 0 && status.IsEnabled)
                {
                    detail = $"Enabled Windows Wake Timers (RTCWAKE=Enable) on active power plan '{status.ActivePlanName}'.";
                    AppLogger.Info("POWER", detail);
                    return true;
                }

                string errs = string.Join("; ", new[] { e1, e2, e3 }.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()));
                detail = $"Could not enable Windows Wake Timers on '{status.ActivePlanName}' (current={status.SettingLabel}). {errs}".Trim();
                AppLogger.Warn("POWER", detail);
                return false;
            }
            catch (Exception ex)
            {
                detail = $"Failed to update Windows Wake Timers: {ex.Message}";
                AppLogger.Error("POWER", detail);
                return false;
            }
        }

        private static (int ExitCode, string StdOut, string StdErr) RunPowerCfg(string arguments)
        {
            var psi = new ProcessStartInfo
            {
                FileName = "powercfg",
                Arguments = arguments,
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var p = Process.Start(psi);
            if (p == null) return (-1, string.Empty, "Failed to start powercfg.");
            string stdout = p.StandardOutput.ReadToEnd();
            string stderr = p.StandardError.ReadToEnd();
            p.WaitForExit(10000);
            return (p.ExitCode, stdout, stderr);
        }

        public static bool CreateDailyBackupTask()
        {
            try
            {
                string exePath = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName ?? string.Empty;
                if (string.IsNullOrEmpty(exePath) || !exePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                DeleteBackupTask();

                string tempXmlPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "BackupTaskConfig.xml");
                string author = WindowsIdentity.GetCurrent().Name;

                string xmlConfig = $@"<?xml version=""1.0"" encoding=""UTF-16""?>
<Task version=""1.2"" xmlns=""http://schemas.microsoft.com/windows/2004/02/mit/task"">
  <RegistrationInfo>
    <Date>{DateTime.Now:yyyy-MM-ddTHH:mm:ss}</Date>
    <Author>{author}</Author>
    <Description>xBackup automated daily midnight incremental backup for Home-PC and Server Backup.</Description>
  </RegistrationInfo>
  <Triggers>
    <CalendarTrigger>
      <StartBoundary>{DateTime.Today:yyyy-MM-dd}T00:00:00</StartBoundary>
      <Enabled>true</Enabled>
      <ScheduleByDay>
        <DaysInterval>1</DaysInterval>
      </ScheduleByDay>
    </CalendarTrigger>
  </Triggers>
  <Principals>
    <Principal id=""Author"">
      <LogonType>InteractiveToken</LogonType>
      <RunLevel>HighestAvailable</RunLevel>
    </Principal>
  </Principals>
  <Settings>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <AllowHardTerminate>true</AllowHardTerminate>
    <StartWhenAvailable>false</StartWhenAvailable>
    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
    <IdleSettings>
      <StopOnIdleEnd>false</StopOnIdleEnd>
      <RestartOnIdle>false</RestartOnIdle>
    </IdleSettings>
    <AllowStartOnDemand>true</AllowStartOnDemand>
    <Enabled>true</Enabled>
    <Hidden>false</Hidden>
    <RunOnlyIfIdle>false</RunOnlyIfIdle>
    <WakeToRun>true</WakeToRun>
    <ExecutionTimeLimit>PT6H</ExecutionTimeLimit>
    <Priority>7</Priority>
  </Settings>
  <Actions Context=""Author"">
    <Exec>
      <Command>""{exePath}""</Command>
      <Arguments>--silent</Arguments>
    </Exec>
  </Actions>
</Task>";

                System.IO.File.WriteAllText(tempXmlPath, xmlConfig, System.Text.Encoding.Unicode);

                var startInfo = new ProcessStartInfo
                {
                    FileName = "schtasks",
                    Arguments = $"/Create /TN \"{TaskName}\" /XML \"{tempXmlPath}\"",
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };

                using var process = Process.Start(startInfo);
                process?.WaitForExit(15000);
                try { System.IO.File.Delete(tempXmlPath); } catch { }
                bool ok = process?.ExitCode == 0;
                AppLogger.Info("SCHEDULER", ok
                    ? $"Registered daily midnight task '{TaskName}' (WakeToRun=true, Limit=PT6H, Exe={exePath})."
                    : $"Failed to register task '{TaskName}' (exit {process?.ExitCode}).");
                if (ok && !GetWakeTimerStatus().IsEnabled)
                {
                    EnableWakeTimersOnActivePlan(out _);
                }
                return ok;
            }
            catch (Exception ex)
            {
                AppLogger.Error("SCHEDULER", $"CreateDailyBackupTask error: {ex.Message}");
                return false;
            }
        }

        public static void DeleteBackupTask()
        {
            try
            {
                var startInfo = new ProcessStartInfo
                {
                    FileName = "schtasks",
                    Arguments = $"/Delete /TN \"{TaskName}\" /F",
                    CreateNoWindow = true,
                    UseShellExecute = false
                };
                using var process = Process.Start(startInfo);
                process?.WaitForExit(10000);
            }
            catch { }
        }

        public static bool DoesLoginTrayTaskExist()
        {
            try
            {
                var startInfo = new ProcessStartInfo
                {
                    FileName = "schtasks",
                    Arguments = $"/Query /TN \"{LoginTaskName}\"",
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                using var process = Process.Start(startInfo);
                process?.WaitForExit(10000);
                return process?.ExitCode == 0;
            }
            catch
            {
                return false;
            }
        }

        public static string GetLoginTrayTaskSummary()
        {
            try
            {
                string script = $@"
$t = Get-ScheduledTask -TaskName '{LoginTaskName}' -ErrorAction SilentlyContinue;
if (-not $t) {{ Write-Output 'Not registered'; return; }}
$act = ($t.Actions | Select-Object -First 1);
Write-Output ""Enabled | Launches at login (--tray) | $($act.Execute) $($act.Arguments)"";";
                return VhdxManager.RunPowerShell(script, 15000).Trim();
            }
            catch
            {
                return DoesLoginTrayTaskExist() ? "Enabled (Launches in System Tray at Login)" : "Not registered";
            }
        }

        public static bool CreateLoginTrayTask(string? exePathOverride = null)
        {
            try
            {
                string exePath = !string.IsNullOrWhiteSpace(exePathOverride)
                    ? exePathOverride
                    : (Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName ?? string.Empty);
                if (string.IsNullOrEmpty(exePath) || !exePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                DeleteLoginTrayTask();

                string tempXmlPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "xBackupTrayTask.xml");
                string author = WindowsIdentity.GetCurrent().Name;

                string xmlConfig = $@"<?xml version=""1.0"" encoding=""UTF-16""?>
<Task version=""1.2"" xmlns=""http://schemas.microsoft.com/windows/2004/02/mit/task"">
  <RegistrationInfo>
    <Date>{DateTime.Now:yyyy-MM-ddTHH:mm:ss}</Date>
    <Author>{author}</Author>
    <Description>Starts xBackup minimized in the system tray at Windows logon for continuous offsite Google Drive protection.</Description>
  </RegistrationInfo>
  <Triggers>
    <LogonTrigger>
      <Enabled>true</Enabled>
      <UserId>{author}</UserId>
      <Delay>PT10S</Delay>
    </LogonTrigger>
  </Triggers>
  <Principals>
    <Principal id=""Author"">
      <UserId>{author}</UserId>
      <LogonType>InteractiveToken</LogonType>
      <RunLevel>HighestAvailable</RunLevel>
    </Principal>
  </Principals>
  <Settings>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <AllowHardTerminate>false</AllowHardTerminate>
    <StartWhenAvailable>true</StartWhenAvailable>
    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
    <IdleSettings>
      <StopOnIdleEnd>false</StopOnIdleEnd>
      <RestartOnIdle>false</RestartOnIdle>
    </IdleSettings>
    <AllowStartOnDemand>true</AllowStartOnDemand>
    <Enabled>true</Enabled>
    <Hidden>false</Hidden>
    <RunOnlyIfIdle>false</RunOnlyIfIdle>
    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
    <Priority>7</Priority>
  </Settings>
  <Actions Context=""Author"">
    <Exec>
      <Command>""{exePath}""</Command>
      <Arguments>--tray</Arguments>
    </Exec>
  </Actions>
</Task>";

                System.IO.File.WriteAllText(tempXmlPath, xmlConfig, System.Text.Encoding.Unicode);

                var startInfo = new ProcessStartInfo
                {
                    FileName = "schtasks",
                    Arguments = $"/Create /TN \"{LoginTaskName}\" /XML \"{tempXmlPath}\"",
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };

                using var process = Process.Start(startInfo);
                process?.WaitForExit(15000);
                try { System.IO.File.Delete(tempXmlPath); } catch { }
                bool ok = process?.ExitCode == 0;
                AppLogger.Info("SCHEDULER", ok
                    ? $"Registered login tray autostart task '{LoginTaskName}' (Exe={exePath} --tray)."
                    : $"Failed to register login tray autostart task '{LoginTaskName}' (exit {process?.ExitCode}).");
                return ok;
            }
            catch (Exception ex)
            {
                AppLogger.Error("SCHEDULER", $"CreateLoginTrayTask error: {ex.Message}");
                return false;
            }
        }

        public static void DeleteLoginTrayTask()
        {
            try
            {
                var startInfo = new ProcessStartInfo
                {
                    FileName = "schtasks",
                    Arguments = $"/Delete /TN \"{LoginTaskName}\" /F",
                    CreateNoWindow = true,
                    UseShellExecute = false
                };
                using var process = Process.Start(startInfo);
                process?.WaitForExit(10000);
            }
            catch { }
        }
    }
}
