// ════════════════════════════════════════════════════════════════════════════
// LogRules.cs  ·  What Systema's log keeps and writes, and what a report holds
// ════════════════════════════════════════════════════════════════════════════
//
// "Keep a log" (Settings > Backup and support, on by default) can be turned off. These rules say
// what happens to each line Systema logs. FIRST MATCH WINS, and the rule's name is the reason.
// Pure, so every rule is unit-tested (LogRulesTests).
//
// Home's Today list listens to the same lines (ActivityFeed), so it keeps working with the log
// off: the rules only decide what's kept for the activity log and the report, and what's written
// to the log files.
//
// RELATED FILES
//   Services/LoggerService.cs        — applies the decision to every line; builds the reports
//   Services/SettingsService.cs      — LoggingEnabled, the saved switch
//   ViewModels/SettingsViewModel.cs  — the switch; "Copy diagnostic report" greys out while it's off
// ════════════════════════════════════════════════════════════════════════════

namespace Systema.Core;

/// <summary>What the rules know: whether "Keep a log" is on.</summary>
internal readonly record struct LogFacts(bool LogOn);

/// <summary>What happens to a logged line. A class, so swapping it is one atomic write.</summary>
internal sealed record LogDecision(bool Keep, bool Write, string Rule);

internal static class LogRules
{
    /// <summary>The last log lines a diagnostic report or crash report includes (was 200 and 60).</summary>
    public const int ReportLines = 800;

    /// <summary>The errors a diagnostic report lists, with their stack traces (was 10).</summary>
    public const int ReportErrors = 25;

    /// <summary>The warnings a diagnostic report lists. Most problems are logged as warnings, and
    /// the report never showed them.</summary>
    public const int ReportWarnings = 50;

    private sealed record Rule(string Name, Func<LogFacts, bool> Applies, bool Keep, bool Write);

    /// <summary>
    /// FIRST MATCH WINS:
    ///   1. The log is turned off   → nothing kept or written (Today on Home still hears every line)
    ///   2. The log is on           → kept for the activity log and the report, written to the log file
    /// </summary>
    private static readonly Rule[] Rules =
    {
        new("The log is turned off", f => !f.LogOn, Keep: false, Write: false),
        new("The log is on",         _ => true,     Keep: true,  Write: true),
    };

    /// <summary>The rule names, in order (pinned by LogRulesTests).</summary>
    public static IEnumerable<string> RuleNames => Rules.Select(r => r.Name);

    public static LogDecision Decide(LogFacts f)
    {
        foreach (var rule in Rules)
            if (rule.Applies(f)) return new(rule.Keep, rule.Write, rule.Name);
        return new(true, true, "");   // unreachable: the last rule always applies
    }
}
