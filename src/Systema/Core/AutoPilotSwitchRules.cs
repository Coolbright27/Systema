// ════════════════════════════════════════════════════════════════════════════
// AutoPilotSwitchRules.cs  ·  Which switches Auto Pilot keeps in place, and when they're locked
// ════════════════════════════════════════════════════════════════════════════
//
// While Auto Pilot Mode is on, its keeper puts every item of its checklist back within 5 minutes.
// Most pages locked those switches, but six could still be turned off (Launch Boost, Foreground
// priority boost, Maximum system responsiveness, Stable timer resolution, Priority graphics and
// audio scheduling) and Auto Pilot then quietly turned them back on (audit #22). A lock has to
// follow what Auto Pilot really does on THIS PC: it never touches the power plan or the timer on
// a laptop, so those aren't locked there.
//
// Each switch is named by its card's RecommendKey. The card works the lock out itself
// (Controls/SettingsCard.cs, IsAutoPilotLocked) and the switch's style shows it (AutoPilotToggle in
// Dark.xaml). FIRST MATCH WINS; pure, so the rules are unit-tested (AutoPilotSwitchRulesTests).
// ════════════════════════════════════════════════════════════════════════════

namespace Systema.Core;

internal readonly record struct AutoPilotSwitchFacts(
    /// <summary>Auto Pilot Mode is on.</summary>
    bool AutoPilotOn,
    /// <summary>Auto Pilot keeps this switch's setting in place on this PC.</summary>
    bool ManagedOnThisPc);

internal readonly record struct AutoPilotSwitchDecision(bool Locked, string Rule);

internal static class AutoPilotSwitchRules
{
    /// <summary>
    /// Auto Pilot's checklist items that have a switch: the card's RecommendKey, the checklist label
    /// (DashboardViewModel), and whether Auto Pilot manages it on a PC. A missing PC profile (not
    /// read yet) counts as "not on this PC" for the per-PC ones, so nothing is locked on a guess.
    /// </summary>
    internal static readonly (string Key, string Item, Func<PcProfile?, bool> OnThisPc)[] Switches =
    {
        ("PrivacyCleanup",     "Privacy & background services", _  => true),
        ("NoTelemetryPro",     "No Telemetry Pro",              _  => true),
        ("PerformanceMode",    "Power plan",                    pc => pc != null && RecommendationRules.WantsHighPerformancePlan(pc)),
        ("GameBoost",          "Game Boost",                    _  => true),
        ("PreviewUpdates",     "Preview updates",               _  => true),
        ("CoreParking",        "CPU core efficiency",           _  => true),
        ("LaunchOnStartup",    "Launch on startup",             _  => true),
        ("NtfsLastAccess",     "NTFS last-access timestamps",   _  => true),
        ("ForegroundBoost",    "Foreground priority boost",     _  => true),
        ("LaunchBoost",        "Launch Boost",                  _  => true),
        ("DisableMpo",         "Disable MPO",                   _  => true),   // kept ON on NVIDIA, still Auto Pilot's
        ("GpuRecoveryTimeout", "Extend GPU recovery timeout",   _  => true),
        ("MaxResponsiveness",  "Maximum system responsiveness", _  => true),
        ("TimerResolution",    "Stable timer resolution",       pc => pc != null && RecommendationRules.WantsTimerResolution(pc)),
        ("PriorityGraphics",   "Priority graphics scheduling",  _  => true),
        ("AudioScheduling",    "Priority audio scheduling",     _  => true),
    };

    /// <summary>True when the card's key is one of Auto Pilot's switches at all (on any PC).</summary>
    public static bool IsAutoPilotSwitch(string? key) =>
        key != null && Switches.Any(s => s.Key == key);

    /// <summary>True when Auto Pilot keeps this switch's setting in place on this PC.</summary>
    public static bool Manages(string? key, PcProfile? pc) =>
        key != null && Switches.Any(s => s.Key == key && s.OnThisPc(pc));

    private sealed record Rule(string Name, Func<AutoPilotSwitchFacts, bool> Applies, bool Locked);

    /// <summary>
    /// FIRST MATCH WINS:
    ///   1. Auto Pilot Mode is off                   → unlocked
    ///   2. Auto Pilot doesn't manage it on this PC  → unlocked
    ///   3. Auto Pilot keeps it in place             → locked
    /// </summary>
    private static readonly Rule[] Rules =
    {
        new("Auto Pilot Mode is off",                  f => !f.AutoPilotOn,     false),
        new("Auto Pilot doesn't manage it on this PC", f => !f.ManagedOnThisPc, false),
        new("Auto Pilot keeps it in place",            _ => true,               true),
    };

    /// <summary>The rule names, in order (pinned by AutoPilotSwitchRulesTests).</summary>
    public static IEnumerable<string> RuleNames => Rules.Select(r => r.Name);

    public static AutoPilotSwitchDecision Decide(AutoPilotSwitchFacts f)
    {
        foreach (var rule in Rules)
            if (rule.Applies(f)) return new(rule.Locked, rule.Name);
        return new(false, "");   // unreachable: the last rule always applies
    }
}
