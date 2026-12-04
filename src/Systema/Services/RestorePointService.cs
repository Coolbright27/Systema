// ════════════════════════════════════════════════════════════════════════════
// RestorePointService.cs  ·  Creates, lists, and deletes Windows restore points
// ════════════════════════════════════════════════════════════════════════════
//
// Uses WMI SystemRestore for create and list, and rstrui.exe for the user-facing
// restore wizard (Windows can't restore while running).
//
// HONEST RESULTS (0.7.379, audits #41 and #42)
//   Windows makes at most one restore point a day and still answers "success" when it
//   skips one, so the list is read before and after asking and Core/RestorePointRules.cs
//   says what really happened. Deleting used to run Remove-ComputerRestorePoint, a
//   command that doesn't exist, so it failed every time. Deleting is now handed to
//   Windows' own System Protection settings: an app deleting restore points itself is
//   something Defender watches for, because ransomware does it.
//
// RELATED FILES
//   Models/RestorePointInfo.cs           — data shape for a listed restore point
//   ServicesViewModel.cs                 — restore point button on the Services tab
//   ToolsViewModel.cs                    — restore point button on the Tools tab
//   Views/RestorePointManagerWindow.xaml — Manage Restore Points window
//   ViewModels/SettingsViewModel.cs      — opens the manager from Settings tab
// ════════════════════════════════════════════════════════════════════════════

using System.Diagnostics;
using System.Management;
using Systema.Core;
using Systema.Models;

namespace Systema.Services;

public class RestorePointService
{
    // ── Create ────────────────────────────────────────────────────────────────

    public async Task<TweakResult> CreateAsync(string description) =>
        (await CreateForChangeAsync(description)).Result;

    /// <summary>What asking for a restore point gave: what happened (Core/RestorePointRules.cs),
    /// the restore point there is to go back to (new, or today's), and the honest message.</summary>
    internal readonly record struct Made(RestorePointOutcome Outcome, RestorePointStamp? Point, TweakResult Result);

    /// <summary>
    /// Asks Windows for a restore point and says what really happened, with the restore point to
    /// go back to: the new one, or the one Windows made in the last 24 hours instead.
    /// </summary>
    internal async Task<Made> CreateForChangeAsync(string description)
    {
        // The newest restore point before asking, so a "success" that made nothing shows up.
        var before = Newest(await GetRestorePointsAsync());
        int returnValue;
        try
        {
            returnValue = await Task.Run(() =>
            {
                var scope  = new ManagementScope(@"\\.\root\default");
                var path   = new ManagementPath("SystemRestore");
                using var cls = new ManagementClass(scope, path, null);
                var inParams  = cls.GetMethodParameters("CreateRestorePoint");
                inParams["Description"]      = description;
                inParams["RestorePointType"] = 12; // MODIFY_SETTINGS
                inParams["EventType"]        = 100;  // BEGIN_SYSTEM_CHANGE
                var result = cls.InvokeMethod("CreateRestorePoint", inParams, null);
                return System.Convert.ToInt32(result["ReturnValue"]);
            });
        }
        catch (Exception ex)
        {
            return new Made(RestorePointOutcome.Refused, null, TweakResult.FromException(ex));
        }

        var after    = returnValue == 0 ? Newest(await GetRestorePointsAsync()) : null;
        var now      = DateTime.Now;
        var decision = RestorePointRules.Decide(new RestorePointFacts(returnValue, before, after, now));
        var message  = decision.Outcome switch
        {
            RestorePointOutcome.Created         => TweakResult.Ok("Restore point created."),
            RestorePointOutcome.AlreadyOneToday => TweakResult.Fail(
                $"Windows didn't make a new restore point because it already made one at {RestorePointRules.When(after!.Value.CreatedAt, now)}. " +
                "You can still go back to that one."),
            RestorePointOutcome.NotMade         => TweakResult.Fail(
                "Windows said yes but didn't make a restore point. System Protection may be turned off for your system drive."),
            _                                   => TweakResult.Fail(RefusedMessage(returnValue)),
        };
        var point = decision.Outcome is RestorePointOutcome.Created or RestorePointOutcome.AlreadyOneToday ? after : null;
        return new Made(decision.Outcome, point, message);
    }

    /// <summary>The newest restore point in a list, by its number.</summary>
    private static RestorePointStamp? Newest(List<RestorePointInfo> points) =>
        points.Count == 0 ? null
            : points.OrderByDescending(p => p.SequenceNumber).Select(p => new RestorePointStamp(p.SequenceNumber, p.CreatedAt)).First();

    /// <summary>Windows' known "no" answers, in words.</summary>
    private static string RefusedMessage(int returnValue) => returnValue switch
    {
        // Windows throttles restore point creation to one per 24 hours
        // (unless the machine is joined to a domain with override policy).
        // 0x80042306 = -2147213562: SR_ALREADY_CREATED_TODAY
        var c when c == unchecked((int)0x80042306) || c == -2147213562
            => "Windows only allows one restore point to be created per 24 hours. " +
               "A restore point already exists from today. Try again tomorrow, or " +
               "open Restore Point Manager to see existing points.",
        // 0x80042302: SR disabled by policy or System Protection is off
        var c when c == unchecked((int)0x80042302) || c == -2147213566
            => "System Protection is disabled for drive C:. " +
               "Enable it in Control Panel → System → System Protection before creating restore points.",
        // 0x80042301: insufficient disk space for System Protection
        var c when c == unchecked((int)0x80042301) || c == -2147213567
            => "Not enough disk space to create a restore point. " +
               "Free up space on C: or reduce the System Protection disk usage limit.",
        _ => $"Restore point creation returned code {returnValue} (0x{returnValue:X8})."
    };

    // ── List ──────────────────────────────────────────────────────────────────

    /// <summary>Returns all restore points on this machine, newest first.</summary>
    public async Task<List<RestorePointInfo>> GetRestorePointsAsync()
    {
        return await Task.Run(() =>
        {
            var list = new List<RestorePointInfo>();
            try
            {
                var scope = new ManagementScope(@"\\.\root\default");
                var query = new ObjectQuery("SELECT * FROM SystemRestore");
                using var searcher = new ManagementObjectSearcher(scope, query);

                foreach (ManagementObject obj in searcher.Get())
                {
                    var creationRaw = obj["CreationTime"]?.ToString() ?? "";
                    DateTime dt = DateTime.MinValue;
                    if (!string.IsNullOrEmpty(creationRaw))
                    {
                        try { dt = ManagementDateTimeConverter.ToDateTime(creationRaw); }
                        catch { }
                    }

                    int rpType   = System.Convert.ToInt32(obj["RestorePointType"] ?? 12);
                    string label = rpType switch
                    {
                        0  => "App Install",
                        1  => "App Uninstall",
                        6  => "Manual Backup",
                        10 => "Driver Install",
                        12 => "Settings Change",
                        13 => "Cancelled",
                        _  => "System"
                    };

                    list.Add(new RestorePointInfo
                    {
                        SequenceNumber = System.Convert.ToInt32(obj["SequenceNumber"] ?? 0),
                        Description    = obj["Description"]?.ToString() ?? "Unnamed",
                        CreatedAt      = dt,
                        TypeLabel      = label,
                    });
                }
            }
            catch { }

            // Newest first
            list.Sort((a, b) => b.SequenceNumber.CompareTo(a.SequenceNumber));
            return list;
        });
    }

    // ── Delete ────────────────────────────────────────────────────────────────

    /// <summary>
    /// Opens Windows' own System Protection settings (System Properties, the tab Settings >
    /// System > About > System protection opens), where restore points can be deleted.
    /// Systema used to delete them itself with Remove-ComputerRestorePoint, a command that
    /// doesn't exist, so it failed every time. An app deleting restore points itself is
    /// something Defender watches for, because ransomware does it, so it's Windows' job.
    /// </summary>
    public void OpenSystemProtection()
    {
        try
        {
            Process.Start(new ProcessStartInfo("SystemPropertiesProtection.exe") { UseShellExecute = true });
        }
        catch { /* not there: unusual but non-fatal */ }
    }

    // ── Restore ───────────────────────────────────────────────────────────────

    /// <summary>
    /// Opens the Windows System Restore wizard (rstrui.exe).
    /// Windows cannot restore itself while running, so we hand off to the wizard.
    /// </summary>
    public void OpenSystemRestoreWizard()
    {
        try
        {
            Process.Start(new ProcessStartInfo("rstrui.exe") { UseShellExecute = true });
        }
        catch { /* rstrui not found — unusual but non-fatal */ }
    }
}
