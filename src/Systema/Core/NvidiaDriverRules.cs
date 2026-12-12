// ════════════════════════════════════════════════════════════════════════════
// NvidiaDriverRules.cs  ·  When Systema talks to the NVIDIA driver at all, as ordered rules
// ════════════════════════════════════════════════════════════════════════════
//
// Asking the NVIDIA driver anything (NVAPI) wakes a laptop's NVIDIA GPU. On 2026-12-10 Systema was
// the only thing holding the dev laptop's T1200 awake (74 MB on it, no window open), and the user
// confirmed it: "it was systema i closed it as a test and it slept so in a rule based way make it
// call nvidia less and only if needed remember everything should be rule based not constantly
// checking the driver that's not efficent".
//
// Before 0.7.405 Systema asked the driver about 7 times at every start, every minute all day on a
// laptop (the power-mode check), on every battery-level notification, every 1 to 5 seconds while
// the NVIDIA page was open, and every 30 seconds while Home was open. Now there's no timer at all:
//   1. Read rules        when what Systema remembers has to be read again from the driver
//   2. Settings rules    what a change to NVIDIA's settings files means (Windows reports the change;
//                        nothing polls)
//   3. Power-mode rules  when a laptop's saved power mode is put back
// Whether anything changed comes from the settings files' write time and the driver's version in
// the registry, and neither of those touches the GPU.
//
// FIRST MATCH WINS, and the rule's name is the reason. Pure, so every rule is unit-tested
// (NvidiaDriverRulesTests). Services/NvidiaDriverState.cs gathers the facts.
// ════════════════════════════════════════════════════════════════════════════

namespace Systema.Core;

// ── 1. Reading the driver again ──────────────────────────────────────────────

internal readonly record struct NvidiaReadFacts(
    /// <summary>The user pressed Re-detect on the NVIDIA page.</summary>
    bool UserAsked,
    /// <summary>Nothing has been read from this PC's driver yet (first run, or after Reset).</summary>
    bool NothingKnown,
    /// <summary>A different NVIDIA driver version is installed than at the last read.</summary>
    bool DriverChanged,
    /// <summary>NVIDIA's settings files were written since Systema last read or wrote them.</summary>
    bool SettingsChanged,
    /// <summary>Systema itself wrote NVIDIA's settings in the last few seconds.</summary>
    bool RightAfterOwnWrite);

internal enum NvidiaReadAction { UseWhatsKnown, Read, AdoptOwnWrite }

internal readonly record struct NvidiaReadDecision(NvidiaReadAction Action, string Rule);

// ── 2. NVIDIA's settings files changed ───────────────────────────────────────

internal readonly record struct SettingsChangeFacts(
    /// <summary>The files hold something other than what Systema last read or wrote.</summary>
    bool Changed,
    /// <summary>Systema itself wrote NVIDIA's settings in the last few seconds.</summary>
    bool RightAfterOwnWrite);

internal enum SettingsChangeAction { Nothing, AdoptOwnWrite, SomeoneElseChangedThem }

internal readonly record struct SettingsChangeDecision(SettingsChangeAction Action, string Rule);

// ── 3. A laptop's saved power mode ───────────────────────────────────────────

internal enum PowerModeTrigger
{
    /// <summary>Once, shortly after Systema starts.</summary>
    Startup,
    /// <summary>Plugged in or unplugged.</summary>
    PowerSourceChanged,
    /// <summary>A power notification that only changed the battery level.</summary>
    BatteryLevelOnly,
    /// <summary>Something other than Systema wrote NVIDIA's settings (the NVIDIA app, a driver update).</summary>
    NvidiaSettingsChanged,
}

internal readonly record struct PowerModeKeepFacts(
    bool Laptop,
    PowerModeTrigger Trigger,
    /// <summary>The user saved a mode for the power source the laptop is on now.</summary>
    bool HasSavedMode,
    /// <summary>What Systema knows about the driver is current (same driver, settings files unchanged).</summary>
    bool KnownCurrent,
    /// <summary>What Systema knows says the driver already holds the saved mode.</summary>
    bool KnownMatches);

internal enum PowerModeKeepAction { Nothing, ReadThenDecide, PutSavedModeBack }

internal readonly record struct PowerModeKeepDecision(PowerModeKeepAction Action, string Rule);

internal static class NvidiaDriverRules
{
    /// <summary>How long after Systema's own write a change to NVIDIA's settings files is taken as
    /// that write (the driver may finish writing the file a moment after the call returns).</summary>
    internal static readonly TimeSpan OwnWriteWindow = TimeSpan.FromSeconds(15);

    // ── 1 ────────────────────────────────────────────────────────────────────

    private sealed record ReadRule(string Name, Func<NvidiaReadFacts, bool> Applies, NvidiaReadAction Action);

    /// <summary>
    /// FIRST MATCH WINS, whenever a page needs the driver's values:
    ///   1. You asked Systema to look again                      → read (one session)
    ///   2. Nothing read from this driver yet                    → read
    ///   3. A different NVIDIA driver is installed               → read (a driver update resets settings)
    ///   4. Only Systema's own write since                       → keep what's known, note the new file time
    ///   5. NVIDIA's settings changed since Systema last read     → read (the NVIDIA app changed something)
    ///   6. Nothing changed                                      → use what Systema already knows, no driver call
    /// </summary>
    private static readonly ReadRule[] ReadRules =
    {
        new("You asked Systema to look again",                       f => f.UserAsked,                                NvidiaReadAction.Read),
        new("Nothing read from this driver yet",                     f => f.NothingKnown,                             NvidiaReadAction.Read),
        new("A different NVIDIA driver is installed",                f => f.DriverChanged,                            NvidiaReadAction.Read),
        new("Only Systema's own write since",                        f => f.SettingsChanged && f.RightAfterOwnWrite,  NvidiaReadAction.AdoptOwnWrite),
        new("NVIDIA's settings changed since Systema last read them", f => f.SettingsChanged,                          NvidiaReadAction.Read),
        new("Nothing changed",                                       _ => true,                                       NvidiaReadAction.UseWhatsKnown),
    };

    public static IEnumerable<string> ReadRuleNames => ReadRules.Select(r => r.Name);

    public static NvidiaReadDecision DecideRead(NvidiaReadFacts f)
    {
        foreach (var rule in ReadRules)
            if (rule.Applies(f)) return new(rule.Action, rule.Name);
        return new(NvidiaReadAction.UseWhatsKnown, "");   // unreachable: the last rule always applies
    }

    // ── 2 ────────────────────────────────────────────────────────────────────

    private sealed record ChangeRule(string Name, Func<SettingsChangeFacts, bool> Applies, SettingsChangeAction Action);

    /// <summary>
    /// FIRST MATCH WINS, a few seconds after Windows reports NVIDIA's settings files changed:
    ///   1. Nothing changed after all       → nothing
    ///   2. Only Systema's own write        → note the new file time, nothing else
    ///   3. Someone else changed them       → tell the power-mode check (rules 3)
    /// </summary>
    private static readonly ChangeRule[] ChangeRules =
    {
        new("Nothing changed after all",  f => !f.Changed,            SettingsChangeAction.Nothing),
        new("Only Systema's own write",   f => f.RightAfterOwnWrite,  SettingsChangeAction.AdoptOwnWrite),
        new("Someone else changed them",  _ => true,                  SettingsChangeAction.SomeoneElseChangedThem),
    };

    public static IEnumerable<string> SettingsChangeRuleNames => ChangeRules.Select(r => r.Name);

    public static SettingsChangeDecision DecideSettingsChange(SettingsChangeFacts f)
    {
        foreach (var rule in ChangeRules)
            if (rule.Applies(f)) return new(rule.Action, rule.Name);
        return new(SettingsChangeAction.Nothing, "");   // unreachable
    }

    // ── 3 ────────────────────────────────────────────────────────────────────

    private sealed record KeepRule(string Name, Func<PowerModeKeepFacts, bool> Applies, PowerModeKeepAction Action);

    /// <summary>
    /// FIRST MATCH WINS, at start, on plug/unplug, and when someone else changed NVIDIA's settings.
    /// Never on a timer.
    ///   1. Not a laptop                              → nothing (one mode, set once from the page)
    ///   2. Only the battery level changed            → nothing (no driver call)
    ///   3. No saved mode for this power source       → nothing (a source the user never chose is left alone)
    ///   4. What Systema knows is out of date         → read once, then decide again
    ///   5. The driver already holds the saved mode   → nothing (no driver call)
    ///   6. Put the saved mode back                   → one write
    /// </summary>
    private static readonly KeepRule[] KeepRules =
    {
        new("Not a laptop",                            f => !f.Laptop,                                    PowerModeKeepAction.Nothing),
        new("Only the battery level changed",          f => f.Trigger == PowerModeTrigger.BatteryLevelOnly, PowerModeKeepAction.Nothing),
        new("No saved mode for this power source",     f => !f.HasSavedMode,                              PowerModeKeepAction.Nothing),
        new("What Systema knows is out of date",       f => !f.KnownCurrent,                              PowerModeKeepAction.ReadThenDecide),
        new("The driver already holds the saved mode", f => f.KnownMatches,                               PowerModeKeepAction.Nothing),
        new("Put the saved mode back",                 _ => true,                                         PowerModeKeepAction.PutSavedModeBack),
    };

    public static IEnumerable<string> KeepRuleNames => KeepRules.Select(r => r.Name);

    public static PowerModeKeepDecision DecideKeep(PowerModeKeepFacts f)
    {
        foreach (var rule in KeepRules)
            if (rule.Applies(f)) return new(rule.Action, rule.Name);
        return new(PowerModeKeepAction.Nothing, "");   // unreachable
    }
}
