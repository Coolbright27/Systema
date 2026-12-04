// ════════════════════════════════════════════════════════════════════════════
// AppCleanupRules.cs  ·  What "Select all" ticks on the App cleanup page
// ════════════════════════════════════════════════════════════════════════════
//
// "Select all" used to tick every app on the list, including two that were labelled wrongly:
// Windows 11's own Media Player (listed as the discontinued "Groove Music", because its package
// kept that old name) and the Teams app for work and school (listed as "the consumer version of
// Teams"). One click and Remove took away the default player, or someone's work Teams.
//
// FIRST MATCH WINS, and the rule's name is the reason. They're pure, so every rule is unit-tested
// (AppCleanupRulesTests). They only decide what "Select all" does: any app can still be ticked by
// hand.
//
// RELATED FILES
//   Services/BloatwareService.cs     — the list of apps, and the note on the ones left out
//   ViewModels/BloatwareViewModel.cs — "Select all" asks these rules
// ════════════════════════════════════════════════════════════════════════════

namespace Systema.Core;

internal enum SelectAllAction
{
    /// <summary>"Select all" ticks it.</summary>
    Tick,
    /// <summary>"Select all" leaves it as it is; it can still be ticked by hand.</summary>
    LeaveOut,
}

internal readonly record struct SelectAllDecision(SelectAllAction Action, string Rule);

internal static class AppCleanupRules
{
    /// <summary>Windows 11's Media Player, the default music and video player. The package kept
    /// Groove Music's old name.</summary>
    public const string MediaPlayerPackage = "Microsoft.ZuneMusic";

    /// <summary>The Teams app for work and school accounts.</summary>
    public const string WorkTeamsPackage = "MSTeams";

    /// <summary>Added to the description of an app "Select all" leaves out.</summary>
    public const string LeftOutNote = "Select all leaves this one out.";

    private sealed record Rule(string Name, Func<string, bool> Applies, SelectAllAction Action);

    /// <summary>
    /// FIRST MATCH WINS:
    ///   1. Windows' own media player   → left out
    ///   2. An app for work or school   → left out
    ///   3. Anything else on the list   → ticked
    /// </summary>
    private static readonly Rule[] Rules =
    {
        new("Windows' own media player", p => Is(p, MediaPlayerPackage), SelectAllAction.LeaveOut),
        new("An app for work or school", p => Is(p, WorkTeamsPackage),   SelectAllAction.LeaveOut),
        new("Anything else on the list", _ => true,                      SelectAllAction.Tick),
    };

    private static bool Is(string? package, string name) =>
        string.Equals(package, name, StringComparison.OrdinalIgnoreCase);

    /// <summary>The rule names, in order (pinned by AppCleanupRulesTests).</summary>
    public static IEnumerable<string> RuleNames => Rules.Select(r => r.Name);

    /// <summary>What "Select all" does with the app whose package is <paramref name="packageName"/>.</summary>
    public static SelectAllDecision ForSelectAll(string packageName)
    {
        foreach (var rule in Rules)
            if (rule.Applies(packageName)) return new(rule.Action, rule.Name);
        return new(SelectAllAction.Tick, "");   // unreachable: the last rule always applies
    }
}
