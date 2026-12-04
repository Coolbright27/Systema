// ════════════════════════════════════════════════════════════════════════════
// ServiceCleanupRules.cs  ·  What Service cleanup does with each service, as ordered rules
// ════════════════════════════════════════════════════════════════════════════
//
// Service cleanup (Services/ServiceControlService.cs) walks the background services that are
// Recommended for this PC and asks these rules what to do with each one; turning it off asks the
// undo rules. Whether the cleanup is done (the Dashboard checklist, the switch on the Services
// page, Auto Pilot putting it back) is asked of the same rules: done means no rule has anything
// left to change, so those three and the cleanup itself can never disagree.
//
// FIRST MATCH WINS, and a rule's name is the reason. They're pure, so every rule is unit-tested
// (ServiceCleanupManualTests). Anything no rule recognises is left alone.
//
// RELATED FILES
//   Services/ServiceControlService.cs — gathers the facts and does what the rules decide

namespace Systema.Core;

/// <summary>What the cleanup rules know about one service.</summary>
internal sealed record ServiceFacts(
    /// <summary>Its Start value now: 2 Automatic, 3 Manual, 4 Disabled (-1 when it can't be read).</summary>
    int Start,
    /// <summary>What the cleanup gives it: Manual, or Disabled for the few Windows ships off
    /// (ServiceControlService.CleanupTarget).</summary>
    int Target,
    /// <summary>No Telemetry Pro is on and keeps this one Disabled.</summary>
    bool NoTelemetryProOwns,
    /// <summary>Systema recorded how it started before changing it (every version since 0.7.209).</summary>
    bool Recorded,
    /// <summary>The user switched it off themselves on the Services page.</summary>
    bool UsersChoice,
    /// <summary>Windows refused to change it when its Start value was this (null: never refused).</summary>
    int? RefusedAt = null);

internal enum CleanupAction
{
    /// <summary>Leave it as it is.</summary>
    Leave,
    /// <summary>Record how it starts now, give it the target, and stop it: it was running only
    /// because it started with Windows. If something needs it, it starts again.</summary>
    Change,
    /// <summary>An older Systema disabled it: back to Manual. Its record stays for the undo.</summary>
    BackToManual,
}

internal readonly record struct CleanupDecision(CleanupAction Action, string Rule);

internal enum UndoAction
{
    /// <summary>Leave it as it is.</summary>
    Leave,
    /// <summary>Put back the start type it had before Systema changed it.</summary>
    PutBack,
}

internal readonly record struct UndoDecision(UndoAction Action, string Rule);

internal static class ServiceCleanupRules
{
    private const int Automatic = 2, Manual = 3, Disabled = 4;

    private sealed record CleanupRule(string Name, Func<ServiceFacts, bool> Applies, CleanupAction Action);

    /// <summary>
    /// Turning the cleanup on, FIRST MATCH WINS:
    ///   1. No Telemetry Pro keeps it off            → leave (that feature's, while it's on)
    ///   2. Already set                              → leave
    ///   3. You turned it off on the Services page   → leave
    ///   4. Turned off outside Systema               → leave
    ///   5. An older Systema turned it off           → back to Manual
    ///   6. Turned on by you or an app               → leave (one Windows ships off)
    ///   7. Windows won't let it change              → leave (while it's still as it was then)
    ///   8. Starts with Windows                      → start only when needed
    ///   9. Anything else                            → leave
    /// </summary>
    private static readonly CleanupRule[] CleanupRules =
    {
        // wercplsupport is in both lists. Manual here would make No Telemetry Pro read "off", Auto
        // Pilot would put it back, and the two would flip it forever.
        new("No Telemetry Pro keeps it off",          f => f.NoTelemetryProOwns,                       CleanupAction.Leave),
        new("Already set",                            f => f.Start == f.Target,                        CleanupAction.Leave),
        new("You turned it off on the Services page", f => f.Start == Disabled && f.UsersChoice,       CleanupAction.Leave),
        // No record: you did it in Windows, your organization did, or Windows itself.
        new("Turned off outside Systema",             f => f.Start == Disabled && !f.Recorded,         CleanupAction.Leave),
        // Older versions wrote Disabled for everything, and a disabled service can't start even
        // when something needs it: a scan, the touch keyboard, Mobile Hotspot, Cast, Phone Link.
        new("An older Systema turned it off",         f => f.Start == Disabled && f.Target == Manual,  CleanupAction.BackToManual),
        // Remote Registry, Routing and Remote Access and Net.Tcp Port Sharing ship off. Switched on,
        // something needs them: IT managing the PC, a VPN server, an app built on them.
        new("Turned on by you or an app",             f => f.Target == Disabled,                       CleanupAction.Leave),
        // A service Windows protects refuses the change. It used to stay "to do" forever: the
        // cleanup never read done, its switch read off, and Auto Pilot retried it (audit #37).
        // Only while it's still as it was when refused: once its start type changes, it's asked again.
        new("Windows won't let it change",            f => f.RefusedAt == f.Start,                     CleanupAction.Leave),
        new("Starts with Windows",                    f => f.Start is >= 0 and <= Automatic,           CleanupAction.Change),
        new("Anything else",                          _ => true,                                       CleanupAction.Leave),
    };

    private sealed record UndoRule(string Name, Func<ServiceFacts, Lazy<int>, bool> Applies, UndoAction Action);

    /// <summary>
    /// Turning the cleanup off, FIRST MATCH WINS:
    ///   1. No Telemetry Pro keeps it off            → leave (that feature's, while it's on)
    ///   2. You turned it off on the Services page   → leave
    ///   3. Not Systema's setting                    → leave (someone has changed it since)
    ///   4. Already how it was                       → leave
    ///   5. Put back                                 → the start type it had before
    /// </summary>
    private static readonly UndoRule[] UndoRules =
    {
        new("No Telemetry Pro keeps it off",          (f, _) => f.NoTelemetryProOwns,                 UndoAction.Leave),
        new("You turned it off on the Services page", (f, _) => f.Start == Disabled && f.UsersChoice, UndoAction.Leave),
        // Systema's change is still in place when it holds what the cleanup sets (with a record) or
        // what older versions set: Disabled, recorded or not (before 0.7.209 nothing was recorded).
        new("Not Systema's setting",                  (f, _) => f.Start != Disabled && !(f.Recorded && f.Start == f.Target), UndoAction.Leave),
        new("Already how it was",                     (f, o) => o.Value == f.Start,                   UndoAction.Leave),
        new("Put back",                               (_, _) => true,                                 UndoAction.PutBack),
    };

    /// <summary>The cleanup rule names, in order (pinned by ServiceCleanupManualTests).</summary>
    public static IEnumerable<string> CleanupRuleNames => CleanupRules.Select(r => r.Name);

    /// <summary>The undo rule names, in order (pinned by ServiceCleanupManualTests).</summary>
    public static IEnumerable<string> UndoRuleNames => UndoRules.Select(r => r.Name);

    /// <summary>What turning the cleanup on does with this service.</summary>
    public static CleanupDecision DecideCleanup(ServiceFacts f)
    {
        foreach (var rule in CleanupRules)
            if (rule.Applies(f)) return new(rule.Action, rule.Name);
        return new(CleanupAction.Leave, "");   // unreachable: the last rule always applies
    }

    /// <summary>
    /// What turning the cleanup off does with this service. <paramref name="original"/> is the
    /// start type to put back (its record, else the Windows default). Reading it uses the record
    /// up, so it's lazy and only the last two rules read it.
    /// </summary>
    public static UndoDecision DecideUndo(ServiceFacts f, Lazy<int> original)
    {
        foreach (var rule in UndoRules)
            if (rule.Applies(f, original)) return new(rule.Action, rule.Name);
        return new(UndoAction.Leave, "");      // unreachable: the last rule always applies
    }
}
