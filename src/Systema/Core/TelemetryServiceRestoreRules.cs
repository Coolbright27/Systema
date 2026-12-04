// ════════════════════════════════════════════════════════════════════════════
// TelemetryServiceRestoreRules.cs  ·  Turning No Telemetry Pro off: each telemetry service
// ════════════════════════════════════════════════════════════════════════════
//
// No Telemetry Pro sets its telemetry services (DiagTrack, dmwappushservice, the error-reporting,
// diagnostics and vendor collectors) to Disabled. Turning it off used to switch every one of them
// back on, even one that was already off before No Telemetry Pro (the user's choice, or their
// organization's), and even one changed since. Now each service gets one of three outcomes.
//
// FIRST MATCH WINS, and the rule's name is the reason (logged). Pure, so every rule is
// unit-tested (NoTelemetryProUndoTests). Services/ServiceControlService.cs gathers the facts.
// ════════════════════════════════════════════════════════════════════════════

namespace Systema.Core;

internal readonly record struct TelemetryServiceFacts(
    /// <summary>The service is still Disabled, as No Telemetry Pro left it.</summary>
    bool StillOff,
    /// <summary>It was already Disabled before No Telemetry Pro first turned it off.</summary>
    bool OffBeforeNoTelemetryPro);

internal enum TelemetryServiceAction { LeaveAsIs, KeepOff, PutBack }

internal readonly record struct TelemetryServiceDecision(TelemetryServiceAction Action, string Rule);

internal static class TelemetryServiceRestoreRules
{
    private sealed record Rule(string Name, Func<TelemetryServiceFacts, bool> Applies, TelemetryServiceAction Action);

    /// <summary>
    /// FIRST MATCH WINS:
    ///   1. Changed since No Telemetry Pro turned it off  → leave it as it is
    ///   2. It was off before No Telemetry Pro            → keep it off
    ///   3. No Telemetry Pro turned it off                → put back how it started
    ///                                                       (the recorded start type, else Windows' default)
    /// </summary>
    private static readonly Rule[] Rules =
    {
        new("Changed since No Telemetry Pro turned it off", f => !f.StillOff,                TelemetryServiceAction.LeaveAsIs),
        new("It was off before No Telemetry Pro",           f => f.OffBeforeNoTelemetryPro,  TelemetryServiceAction.KeepOff),
        new("No Telemetry Pro turned it off",               _ => true,                       TelemetryServiceAction.PutBack),
    };

    public static IEnumerable<string> RuleNames => Rules.Select(r => r.Name);

    public static TelemetryServiceDecision Decide(TelemetryServiceFacts f)
    {
        foreach (var rule in Rules)
            if (rule.Applies(f)) return new(rule.Action, rule.Name);
        return new(TelemetryServiceAction.LeaveAsIs, "");   // unreachable: the last rule always applies
    }
}
