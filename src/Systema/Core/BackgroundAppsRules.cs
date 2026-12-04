// ════════════════════════════════════════════════════════════════════════════
// BackgroundAppsRules.cs  ·  "Disable background Store apps": moving everyone to the new default
// ════════════════════════════════════════════════════════════════════════════
//
// The switch stops Store apps (Phone Link, Mail and Calendar, and others) running in the background,
// so they stop getting notifications and syncing while they're closed, and Windows 11 has no setting
// left that shows why. It used to be on for everyone with the Systema Engine on, and "Recommended"
// on every PC (audit #58). Since 0.7.378 it's off unless you turn it on.
//
// Everyone it was on for gets what Windows had before Systema back, once, and Today says so. These
// rules decide that one-time step. FIRST MATCH WINS, and the rule's name is the reason. They're
// pure, so every rule is unit-tested (BackgroundAppsRulesTests).
//
// "Hand it back" means the engine's own undo (SystemStabilityService.RestoreTweak): the value Windows
// had before Systema first changed it goes back. If that was "off" too (someone had turned it off
// themselves before Systema did), it stays off.
//
// RELATED FILES
//   ViewModels/TaskSleepViewModel.cs      — runs the step at startup, saves the new default
//   Services/SystemStabilityService.cs    — the switch itself and its recorded original
//   Services/ActivityFeed.cs              — the line in Today
// ════════════════════════════════════════════════════════════════════════════

namespace Systema.Core;

internal readonly record struct BackgroundAppsFacts(
    /// <summary>This PC already went through the step (a later start, or a new install).</summary>
    bool AlreadyMoved,
    /// <summary>Store apps are kept out of the background right now (GlobalUserDisabled = 1).</summary>
    bool TurnedOffNow);

internal enum BackgroundAppsStep
{
    /// <summary>Nothing to do.</summary>
    Nothing,
    /// <summary>Save the new default; Windows' setting is already the default.</summary>
    Remember,
    /// <summary>Put back what Windows had before Systema, then save the new default.</summary>
    HandBack,
}

internal readonly record struct BackgroundAppsDecision(BackgroundAppsStep Step, string Rule);

internal static class BackgroundAppsRules
{
    /// <summary>The engine's new default for "Disable background Store apps": off.</summary>
    public const bool DefaultOn = false;

    /// <summary>Saved under the engine's settings once the step has run.</summary>
    public const string MovedMarker = "BackgroundAppsDefaultMoved";

    private sealed record Rule(string Name, Func<BackgroundAppsFacts, bool> Applies, BackgroundAppsStep Step);

    /// <summary>
    /// FIRST MATCH WINS:
    ///   1. Already moved to the new default             → nothing
    ///   2. Store apps already run in the background     → remember the new default
    ///   3. Kept out of the background by the old default → hand it back
    /// </summary>
    private static readonly Rule[] Rules =
    {
        new("Already moved to the new default",              f => f.AlreadyMoved,  BackgroundAppsStep.Nothing),
        new("Store apps already run in the background",      f => !f.TurnedOffNow, BackgroundAppsStep.Remember),
        new("Kept out of the background by the old default", _ => true,            BackgroundAppsStep.HandBack),
    };

    /// <summary>The rule names, in order (pinned by BackgroundAppsRulesTests).</summary>
    public static IEnumerable<string> RuleNames => Rules.Select(r => r.Name);

    public static BackgroundAppsDecision Decide(BackgroundAppsFacts f)
    {
        foreach (var rule in Rules)
            if (rule.Applies(f)) return new(rule.Step, rule.Name);
        return new(BackgroundAppsStep.Nothing, "");   // unreachable: the last rule always applies
    }
}
