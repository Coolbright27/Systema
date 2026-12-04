// ════════════════════════════════════════════════════════════════════════════
// WatchdogService.cs  ·  Keeps Systema running via a Task Scheduler task
// ════════════════════════════════════════════════════════════════════════════
//
// When "Keep Systema Running" is enabled, this service registers a Task
// Scheduler task that:
//   • Fires immediately on user logon
//   • Repeats every 5 minutes indefinitely
//   • Checks via cmd + tasklist whether Systema.exe is running; launches it if not
//
// The single-instance mutex in App.xaml.cs prevents duplicate instances from
// spawning if the task fires while Systema is already running.
//
// Exit from the tray pauses the task (switches it off, nothing else changes) and
// the next start switches it back on: Core/WatchdogRules.cs decides both.
// ════════════════════════════════════════════════════════════════════════════

using System.Diagnostics;
using Microsoft.Win32.TaskScheduler;
using Systema.Core;

namespace Systema.Services;

public class WatchdogService
{
    private static readonly LoggerService _log = LoggerService.Instance;
    private const string TaskName = "Systema Watchdog";

    // ── Public API ────────────────────────────────────────────────────────────

    public bool IsEnabled
    {
        get
        {
            try
            {
                using var ts = new TaskService();
                return ts.FindTask(TaskName, true) != null;
            }
            catch { return false; }
        }
    }

    /// <summary>
    /// Creates (or replaces) the watchdog scheduled task.
    /// <paramref name="exePath"/> should be the full path to Systema.exe.
    /// </summary>
    public void Enable(string? exePath = null)
    {
        // Fall back to the current process exe path if the caller didn't supply one
        if (string.IsNullOrWhiteSpace(exePath))
            exePath = Process.GetCurrentProcess().MainModule?.FileName ?? string.Empty;

        if (string.IsNullOrWhiteSpace(exePath))
        {
            _log.Warn("Watchdog", "Enable called but could not determine exe path — task not registered");
            return;
        }

        try
        {
            using var ts = new TaskService();
            var td = ts.NewTask();

            td.RegistrationInfo.Description = "Restarts Systema if it ever stops running.";
            td.RegistrationInfo.Author      = "Systema";

            td.Principal.RunLevel = TaskRunLevel.Highest;   // run elevated

            td.Settings.Hidden                    = true;
            td.Settings.DisallowStartIfOnBatteries = false;
            td.Settings.StopIfGoingOnBatteries    = false;
            td.Settings.ExecutionTimeLimit        = TimeSpan.Zero; // no time limit
            td.Settings.MultipleInstances         = TaskInstancesPolicy.IgnoreNew;

            // Logon trigger for the current user, repeating every 5 minutes
            var logon = new LogonTrigger
            {
                UserId = $"{Environment.MachineName}\\{Environment.UserName}",
            };
            logon.Repetition.Interval          = TimeSpan.FromMinutes(5);
            logon.Repetition.StopAtDurationEnd = false;
            td.Triggers.Add(logon);

            // Use cmd.exe with tasklist instead of PowerShell to avoid the
            // visible console window flash that -WindowStyle Hidden doesn't prevent.
            // tasklist exits 0 when the process exists; we use "|| start" so
            // Systema.exe is only launched when tasklist reports it is NOT running.
            string cmdArgs = $"/c tasklist /FI \"IMAGENAME eq Systema.exe\" /NH | findstr /I \"Systema.exe\" >nul || start \"\" \"{exePath}\"";
            td.Actions.Add(new ExecAction("cmd.exe", cmdArgs));

            ts.RootFolder.RegisterTaskDefinition(
                TaskName, td,
                TaskCreation.CreateOrUpdate,
                null, null,
                TaskLogonType.InteractiveToken);

            _log.Info("Watchdog", $"Watchdog task enabled — checks every 5 min ({exePath})");
        }
        catch (Exception ex)
        {
            _log.Error("Watchdog", $"Failed to enable watchdog task: {ex.Message}", ex);
            throw;
        }
    }

    /// <summary>Where Enable registers it. Looked up directly: about 3 ms, where searching every
    /// Task Scheduler folder takes hundreds.</summary>
    private const string TaskPath = "\\" + TaskName;

    /// <summary>Whether the task is installed, and whether Windows will run it. Both false when
    /// Task Scheduler can't be read.</summary>
    public (bool Installed, bool Enabled) ReadState()
    {
        try
        {
            using var ts   = new TaskService();
            using var task = ts.GetTask(TaskPath);
            return task == null ? (false, false) : (true, task.Enabled);
        }
        catch (Exception ex)
        {
            _log.Warn("Watchdog", $"Couldn't read the watchdog task: {ex.Message}");
            return (false, false);
        }
    }

    /// <summary>Switches the task on or off and changes nothing else about it (its trigger and
    /// command stay as they are), then reads it back. True when Windows now has it as asked.</summary>
    public bool SetEnabled(bool enabled)
    {
        try
        {
            using (var ts = new TaskService())
            using (var task = ts.GetTask(TaskPath))
            {
                if (task == null) return false;
                task.Enabled = enabled;
            }
            var (installed, nowEnabled) = ReadState();
            return installed && nowEnabled == enabled;
        }
        catch (Exception ex)
        {
            _log.Warn("Watchdog", $"Couldn't switch the watchdog task {(enabled ? "on" : "off")}: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// You chose Exit from the tray: pause the watchdog so Systema stays closed until it next starts
    /// (Core/WatchdogRules.cs). Never throws: Exit always goes ahead.
    /// </summary>
    public void PauseForExit(SettingsService settings)
    {
        try
        {
            var (installed, enabled) = ReadState();
            var d = WatchdogRules.AtExit(new WatchdogFacts(settings.KeepSystemaRunning, installed, enabled, settings.WatchdogPausedByExit));
            if (d.Action != WatchdogAction.Pause)
            {
                if (installed) _log.Info("Watchdog", $"Exit: watchdog left as it is ({d.Rule})");
                return;
            }
            if (SetEnabled(false))
            {
                settings.WatchdogPausedByExit = true;
                _log.Info("Watchdog", "Exit: watchdog paused, so Systema stays closed until it next starts");
            }
            else
                _log.Warn("Watchdog", "Exit: couldn't pause the watchdog, so it may start Systema again within 5 minutes");
        }
        catch (Exception ex) { _log.Warn("Watchdog", $"Exit: pausing the watchdog failed: {ex.Message}"); }
    }

    /// <summary>
    /// Systema is starting: put the watchdog back if it's missing, or switch it back on if the last
    /// Exit paused it (Core/WatchdogRules.cs). Never throws.
    /// </summary>
    public void CheckAtStart(SettingsService settings)
    {
        try
        {
            var (installed, enabled) = ReadState();
            bool paused = settings.WatchdogPausedByExit;
            var d = WatchdogRules.AtStart(new WatchdogFacts(settings.KeepSystemaRunning, installed, enabled, paused));
            switch (d.Action)
            {
                case WatchdogAction.Reinstall:
                    try
                    {
                        Enable();
                        _log.Info("Watchdog", $"Watchdog task registered again ({d.Rule})");
                    }
                    catch (Exception ex) { _log.Warn("Watchdog", $"Couldn't register the watchdog again: {ex.Message}"); }
                    if (paused) settings.WatchdogPausedByExit = false;   // a new task starts switched on
                    break;

                case WatchdogAction.Resume:
                    if (SetEnabled(true))
                    {
                        settings.WatchdogPausedByExit = false;
                        _log.Info("Watchdog", $"Watchdog switched back on ({d.Rule})");
                    }
                    else
                        _log.Warn("Watchdog", "Couldn't switch the watchdog back on; trying again at the next start");
                    break;

                default:
                    // The pause is Systema's only until this start: a task someone else switched off
                    // later must never be switched on by a leftover note.
                    if (paused) settings.WatchdogPausedByExit = false;
                    break;
            }
        }
        catch (Exception ex) { _log.Warn("Watchdog", $"Start: checking the watchdog failed: {ex.Message}"); }
    }

    /// <summary>Removes the watchdog scheduled task.</summary>
    public void Disable()
    {
        try
        {
            using var ts = new TaskService();
            if (ts.FindTask(TaskName, true) != null)
            {
                ts.RootFolder.DeleteTask(TaskName, exceptionOnNotExists: false);
                _log.Info("Watchdog", "Watchdog task removed");
            }
        }
        catch (Exception ex)
        {
            _log.Error("Watchdog", $"Failed to disable watchdog task: {ex.Message}", ex);
        }
    }
}
