// ════════════════════════════════════════════════════════════════════════════
// PowerPlanService.cs  ·  Power plan switching and CPU cap via P/Invoke
// ════════════════════════════════════════════════════════════════════════════
//
// Switches the active Windows power plan (High Performance / Balanced / Power
// Saver) and can apply a maximum processor state cap. Detects whether the
// machine is on battery via GetSystemPowerStatus P/Invoke. Used by both
// VisualViewModel and HealthScoreService for the Security sub-score.
//
// PLAN IDENTITY (read this before touching Ultimate Performance)
//   `powercfg /list` HIDES High Performance and Ultimate on Modern Standby (S0) laptops. The old
//   code looked for its Ultimate copy in that list, never saw it, and ran /duplicatescheme again
//   on every Performance Mode switch: the dev laptop ended up with 2,017 hidden "Ultimate
//   Performance" plans (2026-11-27). So nothing here decides what exists from `/list`:
//     • schemes are read from the registry, which lists every one, hidden or not;
//     • an Ultimate copy is recognised by the exact FriendlyName/Description it inherits from
//       Windows' template (indirect "@powrprof.dll,-19" strings, the same in every language);
//     • Systema makes at most ONE Ultimate copy, ever, and never on a Modern Standby PC;
//     • every switch is read back, so a refused switch is reported instead of claimed;
//     • RemoveDuplicateUltimatePlans clears the pile-up older versions left behind.
//   The PowerSchemes registry keys are read-only even elevated; deletes go through the power API.
//
// RELATED FILES
//   VisualViewModel.cs      — power plan picker and CPU cap slider
//   DashboardViewModel.cs   — shows current plan on the Dashboard
//   HealthScoreService.cs   — reads plan for the Security sub-score
//   App.xaml.cs             — runs RemoveDuplicateUltimatePlans once at startup
// ════════════════════════════════════════════════════════════════════════════

using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Systema.Core;
using static Systema.Core.ThreadHelper;

namespace Systema.Services;

public class PowerPlanService
{
    private static readonly LoggerService _log = LoggerService.Instance;

    private const string HighPerformanceGuid    = "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c";
    private const string BalancedGuid           = "381b4222-f694-41f0-9685-ff5bb260df2e";
    private const string PowerSaverGuid         = "a1841308-3541-4fab-bc81-f71556f20b4a";
    private const string UltimatePerformanceGuid = "e9a42b02-d5df-448d-aa00-03f14749eb61";

    // Every scheme in the power database, hidden ones included (readable, not writable), and
    // the read-only templates Windows duplicates from.
    private const string PowerSchemesRoot   = @"SYSTEM\CurrentControlSet\Control\Power\User\PowerSchemes";
    private const string DefaultSchemesRoot = @"SYSTEM\CurrentControlSet\Control\Power\User\Default\PowerSchemes";

    /// <summary>Windows' own schemes and power-mode overlays. Never treated as a copy, never deleted.</summary>
    private static readonly HashSet<string> BuiltInSchemes = new(StringComparer.OrdinalIgnoreCase)
    {
        HighPerformanceGuid, BalancedGuid, PowerSaverGuid, UltimatePerformanceGuid,
        "ded574b5-45a0-4f42-8737-46345c09c238",   // Best performance overlay
        "3af9b8d9-7c97-431d-ad78-34a8bfea439f",   // Better performance overlay
        "961cc777-2547-4f9d-8174-7d86181b8a7a",   // Best power efficiency overlay
    };

    // Max processor state sub-group and setting GUIDs (for 99% cap)
    private const string ProcessorSubGroup  = "54533251-82be-4824-96c1-47b60b740d00";
    private const string MaxProcessorState  = "bc5038f7-23e0-4960-96da-33abaf5935ec";

    // ── Battery detection via P/Invoke ─────────────────────────────────────────
    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEM_POWER_STATUS
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public uint BatteryLifeTime;
        public uint BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS status);

    /// <summary>Returns true if the system has a battery (laptop/tablet).</summary>
    public bool HasBattery()
    {
        try
        {
            if (GetSystemPowerStatus(out var status))
                return status.BatteryFlag != 128; // 128 = no battery
            return false;
        }
        catch { return false; }
    }

    /// <summary>Returns true if currently running on battery power (not plugged in).</summary>
    public bool IsOnBattery()
    {
        try
        {
            if (GetSystemPowerStatus(out var status))
                return status.ACLineStatus == 0; // 0 = offline (battery), 1 = online (AC)
            return false;
        }
        catch { return false; }
    }

    /// <summary>
    /// Removes any battery CPU cap by restoring max processor state to 100% on DC.
    /// Does NOT change the active power plan.
    /// </summary>
    public Task<TweakResult> StopBatteryOptimizationAsync()
    {
        return RunOnLargeStackAsync<TweakResult>(() =>
        {
            try
            {
                // Remove the 80% DC CPU cap first
                RestoreMaxProcessorState();

                // Switch back to High Performance (or Ultimate if available)
                PerfPlan plan = ActivateUltimateOrHigh();
                if (plan == PerfPlan.None)
                {
                    _log.Warn("PowerPlanService", "Battery optimization stopped — CPU cap removed, but Windows didn't switch to High Performance");
                    return TweakResult.Fail("Battery optimization disabled and the CPU cap removed, but Windows didn't switch to High Performance.");
                }

                _log.Info("PowerPlanService", $"Battery optimization stopped — restored {PlanName(plan)} + 100% CPU");
                return TweakResult.Ok($"Battery optimization disabled. {PlanName(plan)} plan restored, CPU cap removed.");
            }
            catch (Exception ex)
            {
                return TweakResult.FromException(ex);
            }
        });
    }

    /// <summary>
    /// Switches to High Performance without touching battery optimization state.
    /// Called by VisualViewModel when the user plugs back in while battery optimization is active.
    /// </summary>
    public Task<TweakResult> RestoreHighPerformanceAsync()
    {
        return RunOnLargeStackAsync<TweakResult>(() =>
        {
            try
            {
                PerfPlan plan = ActivateUltimateOrHigh();
                if (plan == PerfPlan.None)
                {
                    _log.Warn("PowerPlanService", "Plugged in — Windows didn't switch to High Performance");
                    return TweakResult.Fail("Plugged in, but Windows didn't switch to High Performance.");
                }

                _log.Info("PowerPlanService", $"Plugged in — restored {PlanName(plan)} plan");
                return TweakResult.Ok($"Plugged in. {PlanName(plan)} plan restored.");
            }
            catch (Exception ex)
            {
                return TweakResult.FromException(ex);
            }
        });
    }

    /// <summary>
    /// The active plan's display name. Read through the power API, not powercfg.exe (the Visual
    /// page asks every second), and decided by GUID, so an Ultimate copy reads "Ultimate
    /// Performance" in every Windows language.
    /// </summary>
    public string GetActivePlan()
    {
        try
        {
            string? guid = ActiveSchemeGuid();
            if (guid == null) return "Unknown";

            switch (guid)
            {
                case HighPerformanceGuid:     return "High Performance";
                case UltimatePerformanceGuid: return "Ultimate Performance";
                case PowerSaverGuid:          return "Power Saver";
                case BalancedGuid:            return "Balanced";
            }
            if (IsUltimateCopy(guid)) return "Ultimate Performance";

            // A custom or OEM plan: its own name, in the user's language.
            return ReadFriendlyName(guid) ?? "Custom plan";
        }
        catch { return "Unknown"; }
    }

    /// <summary>True when High Performance or Ultimate (the template GUID or a copy of it) is the
    /// active plan. Decided by GUID, so it holds in every Windows language.</summary>
    public bool IsHighPerformanceActive()
    {
        string? guid = ActiveSchemeGuid();
        return guid is HighPerformanceGuid or UltimatePerformanceGuid
            || (guid != null && IsUltimateCopy(guid));
    }

    public Task<TweakResult> SetHighPerformanceAsync()
    {
        // Use a large-stack thread: multiple RunPowercfg() calls each spawn powercfg.exe;
        // AV/EDR CreateProcess hooks on the calling thread can overflow a 1 MB threadpool stack.
        return RunOnLargeStackAsync<TweakResult>(() =>
        {
            try
            {
                // Ultimate Performance where Systema may use it, otherwise High Performance.
                // Every switch is read back, so a refusal is reported instead of claimed.
                PerfPlan plan = ActivateUltimateOrHigh();
                if (plan == PerfPlan.None)
                {
                    _log.Warn("PowerPlanService", "Windows didn't switch to High Performance — the power plan is unchanged");
                    return TweakResult.Fail("Windows didn't switch to High Performance, so your power plan is unchanged.");
                }

                _log.Info("PowerPlanService", $"Power plan changed → {PlanName(plan)}");
                return TweakResult.Ok($"{PlanName(plan)} power plan activated.");
            }
            catch (Exception ex)
            {
                return TweakResult.FromException(ex);
            }
        });
    }

    public Task<TweakResult> SetBalancedAsync()
    {
        return RunOnLargeStackAsync<TweakResult>(() =>
        {
            try
            {
                RunPowercfg($"/setactive {BalancedGuid}");
                _log.Info("PowerPlanService", "Power plan changed → Balanced");
                return TweakResult.Ok("Balanced power plan restored.");
            }
            catch (Exception ex)
            {
                return TweakResult.FromException(ex);
            }
        });
    }

    /// <summary>
    /// Caps max processor state to 99% on DC (battery) for the CURRENT plan.
    /// Does NOT switch the active power plan — your current plan stays active.
    /// Only affects battery mode; plugged-in performance is unchanged.
    /// </summary>
    /// <summary>
    /// If on battery, switches to Balanced immediately.
    /// If on AC, does nothing — the plan stays whatever it was.
    /// VisualViewModel.OnPowerModeChanged handles the plug/unplug transitions.
    /// </summary>
    public Task<TweakResult> SetBalancedOnBatteryAsync()
    {
        return RunOnLargeStackAsync<TweakResult>(() =>
        {
            try
            {
                // Cap maximum processor state to 99% on DC (battery) power for ALL plans.
                // This disables turbo boost while allowing normal max frequency.
                foreach (string planGuid in new[] { PowerSaverGuid, BalancedGuid, HighPerformanceGuid })
                {
                    RunPowercfg($"/setdcvalueindex {planGuid} {ProcessorSubGroup} {MaxProcessorState} 99");
                }
                _log.Info("PowerPlanService", "CPU capped to 99% on DC power across all plans");

                if (IsOnBattery())
                {
                    RunPowercfg($"/setactive {BalancedGuid}");
                    _log.Info("PowerPlanService", "On battery — switched active plan to Balanced + 99% CPU cap");
                    return TweakResult.Ok("Balanced plan + 99% CPU cap (turbo boost disabled) activated. Will restore your previous plan when plugged in.");
                }
                else
                {
                    _log.Info("PowerPlanService", "On AC — battery opt enabled, 99% DC cap set, plan unchanged until you unplug");
                    return TweakResult.Ok("Battery optimization active. Balanced plan + 99% CPU cap will apply when you unplug.");
                }
            }
            catch (Exception ex)
            {
                return TweakResult.FromException(ex);
            }
        });
    }

    /// <summary>
    /// If on battery, switches to Power Saver immediately.
    /// If on AC, does nothing — the plan stays whatever it was.
    /// </summary>
    public Task<TweakResult> SetMaxBatteryLifeAsync()
    {
        return RunOnLargeStackAsync<TweakResult>(() =>
        {
            try
            {
                // Cap maximum processor state to 80% on DC (battery) power for ALL plans.
                // This is the key piece — Power Saver alone doesn't cap CPU %, but
                // powercfg /setdcvalueindex applies a real kernel-level cap.
                foreach (string planGuid in new[] { PowerSaverGuid, BalancedGuid, HighPerformanceGuid })
                {
                    RunPowercfg($"/setdcvalueindex {planGuid} {ProcessorSubGroup} {MaxProcessorState} 80");
                }
                _log.Info("PowerPlanService", "CPU capped to 80% on DC power across all plans");

                if (IsOnBattery())
                {
                    RunPowercfg($"/setactive {PowerSaverGuid}");
                    _log.Info("PowerPlanService", "On battery — switched active plan to Power Saver + 80% CPU cap");
                    return TweakResult.Ok("Power Saver + 80% CPU cap activated for maximum battery life.");
                }
                else
                {
                    _log.Info("PowerPlanService", "On AC — battery opt enabled, 80% DC cap set, plan unchanged until you unplug");
                    return TweakResult.Ok("Battery optimization active. Power Saver + 80% CPU cap will apply when you unplug.");
                }
            }
            catch (Exception ex)
            {
                return TweakResult.FromException(ex);
            }
        });
    }

    /// <summary>
    /// Removes the battery CPU cap (restores 100% max processor state) without touching
    /// the active power plan. Called when Battery Mode is set to "Off" so that
    /// Performance Mode controls the plan independently.
    /// </summary>
    public Task<TweakResult> RemoveBatteryCpuCapAsync()
    {
        return RunOnLargeStackAsync<TweakResult>(() =>
        {
            try
            {
                RestoreMaxProcessorState();
                _log.Info("PowerPlanService", "Battery CPU cap removed — plan unchanged");
                return TweakResult.Ok("Battery CPU cap removed.");
            }
            catch (Exception ex) { return TweakResult.FromException(ex); }
        });
    }

    /// <summary>Removes the 80% DC processor cap — restores 100% max state on battery.</summary>
    public void RestoreMaxProcessorState()
    {
        try
        {
            foreach (string planGuid in new[] { PowerSaverGuid, BalancedGuid, HighPerformanceGuid })
            {
                RunPowercfg($"/setdcvalueindex {planGuid} {ProcessorSubGroup} {MaxProcessorState} 100");
            }
            _log.Info("PowerPlanService", "CPU cap restored to 100% on DC power across all plans");
        }
        catch (Exception ex) { _log.Warn("PowerPlanService", $"RestoreMaxProcessorState failed: {ex.Message}"); }
    }

    /// <summary>Restores a named power plan (saved before battery optimization was enabled).</summary>
    public Task<TweakResult> RestorePlanAsync(string planName)
    {
        return RunOnLargeStackAsync<TweakResult>(() =>
        {
            try
            {
                if (planName.Contains("Ultimate", StringComparison.OrdinalIgnoreCase))
                    ActivateUltimateOrHigh();
                else if (planName.Contains("High", StringComparison.OrdinalIgnoreCase))
                    RunPowercfg($"/setactive {HighPerformanceGuid}");
                else if (planName.Contains("Power Saver", StringComparison.OrdinalIgnoreCase))
                    RunPowercfg($"/setactive {PowerSaverGuid}");
                else
                    RunPowercfg($"/setactive {BalancedGuid}");

                string actual = GetActivePlan();
                _log.Info("PowerPlanService", $"Plan restored to: {actual}");
                return TweakResult.Ok($"Plugged in — {actual} plan restored.");
            }
            catch (Exception ex)
            {
                return TweakResult.FromException(ex);
            }
        });
    }

    // ── Ultimate Performance: find it, never pile it up ────────────────────────
    // /duplicatescheme mints a NEW plan GUID every time it succeeds. See the file header for how
    // that produced 2,017 hidden copies and the rules that now make a pile-up impossible.

    /// <summary>Which performance plan a switch actually landed on.</summary>
    private enum PerfPlan { None, Ultimate, HighPerformance }

    private static string PlanName(PerfPlan plan) =>
        plan == PerfPlan.Ultimate ? "Ultimate Performance" : "High Performance";

    /// <summary>
    /// Switches to Ultimate Performance where Systema may use it, otherwise High Performance, and
    /// reports which one Windows really made active (None if it refused both).
    /// <para>
    /// On a Modern Standby (S0) PC Windows hides Ultimate and High Performance. High Performance
    /// still switches fine there (checked on the Dell Precision dev laptop, 2026-11-27), so that is
    /// what it gets, and no Ultimate copy is ever made on one.
    /// </para>
    /// </summary>
    private static PerfPlan ActivateUltimateOrHigh()
    {
        if (!IsModernStandby())
        {
            string? ultimate = FindExistingUltimateGuid() ?? CreateUltimateOnce();
            if (ultimate != null && TrySetActive(ultimate)) return PerfPlan.Ultimate;
        }
        return TrySetActive(HighPerformanceGuid) ? PerfPlan.HighPerformance : PerfPlan.None;
    }

    /// <summary>Switches plans, then reads the active plan back. True only if Windows really switched.</summary>
    private static bool TrySetActive(string guid)
    {
        RunPowercfg($"/setactive {guid}");
        string? now = ActiveSchemeGuid();
        bool ok = string.Equals(now, guid, StringComparison.OrdinalIgnoreCase);
        if (!ok)
            _log.Warn("PowerPlanService", $"Windows didn't switch to plan {guid} (active plan is {now ?? "unknown"})");
        return ok;
    }

    /// <summary>
    /// An Ultimate plan already on this PC: the template GUID itself (editions that ship Ultimate),
    /// else one of the copies (the active one, else the one Systema recorded, else the first), else
    /// the copy Systema recorded even if the user has renamed it. Read from the registry, which lists
    /// hidden plans too. Null if there is none.
    /// </summary>
    private static string? FindExistingUltimateGuid()
    {
        try
        {
            using var schemes = Registry.LocalMachine.OpenSubKey(PowerSchemesRoot);
            if (schemes == null) return null;

            using (var canonical = schemes.OpenSubKey(UltimatePerformanceGuid))
                if (canonical != null) return UltimatePerformanceGuid;

            string recorded = new SettingsService().UltimatePlanGuid;
            var (name, description) = UltimateTemplate.Value;
            var copies = FindUltimateCopies(schemes, name, description);
            string? pick = PickUltimateToKeep(copies, ActiveSchemeGuid(), recorded);
            if (pick != null) return pick;

            if (Guid.TryParse(recorded, out Guid r))
                using (var renamed = schemes.OpenSubKey(r.ToString("D")))
                    if (renamed != null) return r.ToString("D");
            return null;
        }
        catch (Exception ex)
        {
            _log.Warn("PowerPlanService", $"Looking for an existing Ultimate plan failed: {ex.Message}");
            return null;
        }
    }

    // Belt and braces for CreateUltimateOnce: at most one attempt per run, whatever the settings say.
    private static int _ultimateCreateAttempted;

    /// <summary>
    /// Makes the one Ultimate copy Systema is ever allowed to make, and records its GUID.
    /// <para>
    /// The record is written BEFORE /duplicatescheme runs and is never cleared once a copy may
    /// exist, so even if the copy can't be recognised afterwards (a future Windows that names its
    /// copies differently) Systema still never makes a second one; it uses High Performance
    /// instead. A copy the user deletes is not recreated either. Never on a Modern Standby PC.
    /// </para>
    /// </summary>
    private static string? CreateUltimateOnce()
    {
        if (IsModernStandby()) return null;
        var settings = new SettingsService();
        if (!string.IsNullOrEmpty(settings.UltimatePlanGuid)) return null;
        if (Interlocked.Exchange(ref _ultimateCreateAttempted, 1) != 0) return null;

        settings.UltimatePlanGuid = UltimateCreationPending;
        var (stdout, stderr, exit) = RunPowercfgCapture($"/duplicatescheme {UltimatePerformanceGuid}");
        if (exit != 0)
        {
            // powercfg ran and refused (exit > 0): nothing was made, so a later run may try once
            // more. A timeout or failed start (negative) might still have made one, so the record
            // stays and Systema never duplicates again.
            if (exit > 0) settings.UltimatePlanGuid = "";
            _log.Warn("PowerPlanService", $"Ultimate Performance isn't available here (powercfg /duplicatescheme exited {exit}: {stderr.Trim()})");
            return null;
        }

        string? created = ParseNewSchemeGuid(stdout);
        if (created == null)
        {
            _log.Warn("PowerPlanService", "Made an Ultimate Performance copy but couldn't read its GUID; using High Performance and never duplicating again");
            return null;
        }

        settings.UltimatePlanGuid = created;
        _log.Info("PowerPlanService", $"Created the one Ultimate Performance plan Systema uses: {created}");
        return created;
    }

    /// <summary>Recorded while /duplicatescheme runs, so an interrupted or unreadable attempt still blocks another.</summary>
    internal const string UltimateCreationPending = "pending";

    /// <summary>The scheme GUID in powercfg /duplicatescheme's output ("Power Scheme GUID: {guid}  (name)",
    /// localized), skipping the template's own GUID. Null when there isn't one.</summary>
    internal static string? ParseNewSchemeGuid(string output)
    {
        foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(
                     output ?? "", "[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}"))
        {
            string guid = m.Value.ToLowerInvariant();
            if (guid != UltimatePerformanceGuid) return guid;
        }
        return null;
    }

    /// <summary>The exact FriendlyName and Description of Windows' Ultimate template, as stored
    /// (unexpanded). Copies inherit both verbatim. (null, null) if the template can't be read.</summary>
    private static readonly Lazy<(string? Name, string? Description)> UltimateTemplate = new(() =>
    {
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey($@"{DefaultSchemesRoot}\{UltimatePerformanceGuid}");
            return (RawString(k, "FriendlyName"), RawString(k, "Description"));
        }
        catch { return (null, null); }
    });

    private static string? RawString(RegistryKey? key, string name) =>
        key?.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;

    /// <summary>
    /// True when a scheme's stored name and description are EXACTLY the Ultimate template's, i.e. an
    /// untouched /duplicatescheme copy. A plan the user named themselves (even "My Ultimate plan")
    /// or renamed never matches, and with no template to compare against nothing matches.
    /// </summary>
    internal static bool IsUltimateCopy(string? name, string? description, string? templateName, string? templateDescription) =>
        !string.IsNullOrEmpty(templateName) && !string.IsNullOrEmpty(templateDescription) &&
        string.Equals(name, templateName, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(description, templateDescription, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// True for the plans you pick for speed: High Performance, and Ultimate Performance (the
    /// template or an untouched copy of it). Decided by GUID and the template's own name, so it
    /// holds in every Windows language. Core Efficiency never slows these down.
    /// </summary>
    internal static bool IsPerformanceScheme(string? guid) =>
        !string.IsNullOrEmpty(guid) &&
        (guid.Equals(HighPerformanceGuid, StringComparison.OrdinalIgnoreCase) ||
         guid.Equals(UltimatePerformanceGuid, StringComparison.OrdinalIgnoreCase) ||
         IsUltimateCopy(guid));

    /// <summary>
    /// The High Performance and Ultimate Performance plans this PC has: the built-in ones that
    /// exist here, the one Ultimate copy Systema keeps (<see cref="SettingsService.UltimatePlanGuid"/>),
    /// and the active plan when it's one of them. Lower-case GUIDs, no duplicates.
    /// </summary>
    internal static List<string> PerformanceSchemesOnThisPc()
    {
        var found = new List<string>();
        try
        {
            using var schemes = Registry.LocalMachine.OpenSubKey(PowerSchemesRoot);
            if (schemes == null) return found;

            void AddIfPresent(string? guid)
            {
                if (string.IsNullOrEmpty(guid) || !Guid.TryParse(guid, out _)) return;   // "pending" etc.
                string g = guid.ToLowerInvariant();
                if (found.Contains(g)) return;
                using var k = schemes.OpenSubKey(g);
                if (k != null) found.Add(g);
            }

            AddIfPresent(HighPerformanceGuid);
            AddIfPresent(UltimatePerformanceGuid);
            AddIfPresent(new SettingsService().UltimatePlanGuid);
            string? active = ActiveSchemeGuid();
            if (IsPerformanceScheme(active)) AddIfPresent(active);
        }
        catch { }
        return found;
    }

    /// <summary>True when the scheme with this GUID is an untouched Ultimate copy.</summary>
    private static bool IsUltimateCopy(string guid)
    {
        if (BuiltInSchemes.Contains(guid)) return false;
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey($@"{PowerSchemesRoot}\{guid}");
            var (name, description) = UltimateTemplate.Value;
            return k != null && IsUltimateCopy(RawString(k, "FriendlyName"), RawString(k, "Description"), name, description);
        }
        catch { return false; }
    }

    /// <summary>
    /// Every untouched Ultimate copy under <paramref name="schemes"/>, hidden ones included, as sorted
    /// lower-case GUIDs. Windows' own schemes, the template GUID and anything unreadable are left out.
    /// </summary>
    internal static List<string> FindUltimateCopies(RegistryKey schemes, string? templateName, string? templateDescription)
    {
        var copies = new List<string>();
        if (string.IsNullOrEmpty(templateName) || string.IsNullOrEmpty(templateDescription)) return copies;

        foreach (string sub in schemes.GetSubKeyNames())
        {
            if (!Guid.TryParse(sub, out Guid parsed)) continue;
            string guid = parsed.ToString("D");
            if (BuiltInSchemes.Contains(guid)) continue;
            try
            {
                using var k = schemes.OpenSubKey(sub);
                if (k != null && IsUltimateCopy(RawString(k, "FriendlyName"), RawString(k, "Description"), templateName, templateDescription))
                    copies.Add(guid);
            }
            catch { /* unreadable: leave it alone */ }
        }
        copies.Sort(StringComparer.Ordinal);
        return copies;
    }

    /// <summary>The copy to use and keep: the active one, else the one Systema recorded, else the first.</summary>
    internal static string? PickUltimateToKeep(IReadOnlyList<string> copies, string? activeGuid, string? recordedGuid)
    {
        if (copies.Count == 0) return null;
        foreach (string? preferred in new[] { activeGuid, recordedGuid })
        {
            if (string.IsNullOrEmpty(preferred)) continue;
            string? match = copies.FirstOrDefault(c => c.Equals(preferred, StringComparison.OrdinalIgnoreCase));
            if (match != null) return match;
        }
        return copies[0];
    }

    /// <summary>
    /// Clears the pile-up older versions caused: deletes every untouched Ultimate copy except one
    /// (the active one, else the one Systema recorded, else the first) and records the survivor.
    /// Only exact copies of Windows' template are touched; never the template, a built-in plan, the
    /// active plan, or a plan the user named or renamed. The registry keys are read-only even
    /// elevated, so deletes go through the power API (about 2 ms each). With one copy or none it
    /// does nothing, so it is safe on every launch.
    /// </summary>
    /// <returns>How many copies were removed.</returns>
    public static int RemoveDuplicateUltimatePlans()
    {
        try
        {
            using var schemes = Registry.LocalMachine.OpenSubKey(PowerSchemesRoot);
            if (schemes == null) return 0;

            var (name, description) = UltimateTemplate.Value;
            var settings = new SettingsService();
            var result = RemoveDuplicateUltimateCopies(schemes, name, description,
                                                       ActiveSchemeGuid(), settings.UltimatePlanGuid, DeleteScheme);
            if (result.Keep == null) return 0;   // one copy or none: nothing to do

            // Record the survivor so it is the one reused, and so no new copy is ever made.
            settings.UltimatePlanGuid = result.Keep;

            string summary =
                $"Removed {result.Removed} duplicate \"Ultimate Performance\" plan(s) left by older versions; " +
                $"{result.Left} left (kept {result.Keep})" +
                (result.Failed > 0 ? $", Windows refused {result.Failed} delete(s)." : ".");
            if (result.Failed > 0) _log.Warn("PowerPlanService", summary);
            else                   _log.Info("PowerPlanService", summary);
            return result.Removed;
        }
        catch (Exception ex)
        {
            _log.Warn("PowerPlanService", $"Duplicate Ultimate plan cleanup failed: {ex.Message}");
            return 0;
        }
    }

    /// <summary>What a cleanup pass did. Keep is null when there was nothing to clean.</summary>
    internal readonly record struct UltimateCleanup(int Removed, int Failed, int Left, string? Keep);

    /// <summary>
    /// The cleanup itself, against any schemes key and delete function, so tests can run it on a
    /// scratch registry. Deletes every untouched copy except the keeper and the active plan, stops
    /// after 5 refusals in a row rather than grinding through thousands, then counts what is left.
    /// </summary>
    internal static UltimateCleanup RemoveDuplicateUltimateCopies(RegistryKey schemes, string? templateName,
        string? templateDescription, string? activeGuid, string? recordedGuid, Func<string, bool> delete)
    {
        var copies = FindUltimateCopies(schemes, templateName, templateDescription);
        if (copies.Count <= 1) return new(0, 0, copies.Count, null);

        string keep = PickUltimateToKeep(copies, activeGuid, recordedGuid)!;
        int removed = 0, failed = 0, failedInARow = 0;
        foreach (string guid in copies)
        {
            if (guid == keep || string.Equals(guid, activeGuid, StringComparison.OrdinalIgnoreCase)) continue;
            if (delete(guid)) { removed++; failedInARow = 0; continue; }

            failed++;
            if (++failedInARow >= 5) break;
        }

        int left = FindUltimateCopies(schemes, templateName, templateDescription).Count;
        return new(removed, failed, left, keep);
    }

    /// <summary>Deletes one scheme through the power API, falling back to powercfg.</summary>
    private static bool DeleteScheme(string guid)
    {
        try
        {
            Guid g = Guid.Parse(guid);
            if (PowerDeleteScheme(IntPtr.Zero, ref g) == 0) return true;
            return RunPowercfgCapture($"/delete {guid}").exitCode == 0;
        }
        catch { return false; }
    }

    // ── Power API (powrprof.dll, documented) ───────────────────────────────────

    [DllImport("powrprof.dll")]
    private static extern uint PowerGetActiveScheme(IntPtr userRootPowerKey, out IntPtr activePolicyGuid);

    [DllImport("powrprof.dll")]
    private static extern uint PowerReadFriendlyName(IntPtr rootPowerKey, ref Guid schemeGuid,
        IntPtr subGroupOfPowerSettingsGuid, IntPtr powerSettingGuid, byte[]? buffer, ref uint bufferSize);

    [DllImport("powrprof.dll")]
    private static extern uint PowerDeleteScheme(IntPtr rootPowerKey, ref Guid schemeGuid);

    [DllImport("powrprof.dll")]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool GetPwrCapabilities([Out] byte[] systemPowerCapabilities);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);

    /// <summary>The active scheme's GUID (lower case), or null. Falls back to the stored value if the
    /// power API can't answer.</summary>
    internal static string? ActiveSchemeGuid()
    {
        try
        {
            if (PowerGetActiveScheme(IntPtr.Zero, out IntPtr p) == 0 && p != IntPtr.Zero)
            {
                try { return Marshal.PtrToStructure<Guid>(p).ToString("D"); }
                finally { LocalFree(p); }
            }
        }
        catch { /* fall through to the stored value */ }

        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(PowerSchemesRoot);
            return Guid.TryParse(k?.GetValue("ActivePowerScheme") as string, out Guid g) ? g.ToString("D") : null;
        }
        catch { return null; }
    }

    /// <summary>A scheme's display name in the user's language, or null.</summary>
    private static string? ReadFriendlyName(string guid)
    {
        try
        {
            Guid g = Guid.Parse(guid);
            uint size = 0;
            if (PowerReadFriendlyName(IntPtr.Zero, ref g, IntPtr.Zero, IntPtr.Zero, null, ref size) != 0 || size == 0)
                return null;
            var buffer = new byte[size];
            if (PowerReadFriendlyName(IntPtr.Zero, ref g, IntPtr.Zero, IntPtr.Zero, buffer, ref size) != 0)
                return null;
            string name = System.Text.Encoding.Unicode.GetString(buffer).TrimEnd('\0').Trim();
            return name.Length > 0 ? name : null;
        }
        catch { return null; }
    }

    /// <summary>SYSTEM_POWER_CAPABILITIES.AoAc: the PC uses Modern Standby (S0 low power idle).</summary>
    internal const int AoAcOffset = 20;

    internal static bool IsAoAc(byte[] capabilities) =>
        capabilities.Length > AoAcOffset && capabilities[AoAcOffset] != 0;

    private static readonly Lazy<bool> ModernStandby = new(() =>
    {
        try
        {
            var caps = new byte[128];   // SYSTEM_POWER_CAPABILITIES is 76 bytes
            return GetPwrCapabilities(caps) && IsAoAc(caps);
        }
        catch { return false; }
    });

    /// <summary>True on a Modern Standby (S0) PC, where Windows hides Ultimate and High Performance.</summary>
    public static bool IsModernStandby() => ModernStandby.Value;

    private static void RunPowercfg(string args)
    {
        var (_, stderr, exit) = RunPowercfgCapture(args);
        if (exit != 0)
            _log.Warn("PowerPlanService",
                $"powercfg {args} exited {exit}{(string.IsNullOrWhiteSpace(stderr) ? "" : $": {stderr.Trim()}")}");
    }

    /// <summary>
    /// Runs powercfg and returns its stdout, stderr and exit code. Callers that only
    /// care about success use RunPowercfg (which logs failures); callers that need the
    /// output (plan enumeration) use this directly.
    /// </summary>
    private static (string stdout, string stderr, int exitCode) RunPowercfgCapture(string args)
    {
        try
        {
            var psi = new ProcessStartInfo("powercfg", args)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            using var proc = Process.Start(psi);
            if (proc == null) return (string.Empty, "powercfg failed to start", -1);

            // powercfg output is tiny (well under the pipe buffer), so sequential
            // ReadToEnd calls can't deadlock here.
            string stdout = proc.StandardOutput.ReadToEnd();
            string stderr = proc.StandardError.ReadToEnd();
            if (!proc.WaitForExit(5000))
            {
                try { proc.Kill(); } catch { }
                return (stdout, "powercfg timed out", -2);
            }
            return (stdout, stderr, proc.ExitCode);
        }
        catch (Exception ex)
        {
            return (string.Empty, ex.Message, -3);
        }
    }
}
