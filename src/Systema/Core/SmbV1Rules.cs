// ════════════════════════════════════════════════════════════════════════════
// SmbV1Rules.cs  ·  What Auto Pilot does about SMBv1, as ordered rules
// ════════════════════════════════════════════════════════════════════════════
//
// SMBv1 is the old file-sharing protocol WannaCry spread through. Windows 10 (1709 and later) and
// Windows 11 don't install it, and on Home and Pro Windows removes it by itself once it has gone
// unused for a while. So a PC that still has it is almost always one that needs it: an old NAS
// drive, a router's USB storage, a printer that scans to a shared folder. Auto Pilot used to remove
// it anyway, silently, and Home called that "no downside" (audit #33).
//
// Now Auto Pilot never removes it. While it's installed, Home offers removing it as a suggestion,
// worded honestly, and the Windows extras page still lists it. FIRST MATCH WINS, and the rule's
// name is the reason. Pure, so every rule is unit-tested (SmbV1RulesTests).
//
// RELATED FILES
//   ViewModels/DashboardViewModel.cs      — the Auto Pilot line, the pass, and the suggestion
//   Services/OptionalFeaturesService.cs   — whether it's installed, and removing it
// ════════════════════════════════════════════════════════════════════════════

namespace Systema.Core;

/// <summary>What the rules know about SMBv1 on this PC.</summary>
internal readonly record struct SmbV1Facts(
    /// <summary>The SMBv1 driver is on this PC.</summary>
    bool Installed,
    /// <summary>It was removed earlier in this boot; the driver only goes at the next restart.</summary>
    bool RemovalWaitsForRestart);

/// <summary>Auto Pilot's answer: its checklist line, and whether Home suggests removing it.
/// Every answer counts as done for Auto Pilot, which never removes SMBv1 itself.</summary>
internal readonly record struct SmbV1Decision(string Rule, string Detail, bool SuggestRemoving);

internal static class SmbV1Rules
{
    private sealed record Rule(string Name, Func<SmbV1Facts, bool> Applies, string Detail, bool SuggestRemoving);

    /// <summary>
    /// FIRST MATCH WINS:
    ///   1. Not installed                        → nothing to do
    ///   2. Removed, finishes after a restart    → nothing to do (removing it again would rerun DISM)
    ///   3. Installed, so something may use it   → left alone; Home suggests removing it
    /// </summary>
    private static readonly Rule[] Rules =
    {
        new("Not installed",                      f => !f.Installed,             "Not installed",                                  false),
        new("Removed, finishes after a restart",  f => f.RemovalWaitsForRestart, "Removed, finishes after a restart",              false),
        new("Installed, so something may use it", _ => true,                     "Left on: something on your network may use it",  true),
    };

    /// <summary>The rule names, in order (pinned by SmbV1RulesTests).</summary>
    public static IEnumerable<string> RuleNames => Rules.Select(r => r.Name);

    public static SmbV1Decision Decide(SmbV1Facts f)
    {
        foreach (var rule in Rules)
            if (rule.Applies(f)) return new(rule.Name, rule.Detail, rule.SuggestRemoving);
        return new("", "", false);   // unreachable: the last rule always applies
    }
}
