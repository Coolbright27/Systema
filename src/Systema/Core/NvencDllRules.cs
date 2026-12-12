// ════════════════════════════════════════════════════════════════════════════
// NvencDllRules.cs  ·  "NVIDIA encoding": what to do with each encoder file, as ordered rules
// ════════════════════════════════════════════════════════════════════════════
//
// Turning NVIDIA encoding off renames the encoder files (System32\nvEncodeAPI64.dll and
// SysWOW64\nvEncodeAPI.dll) to ".off"; turning it on renames them back. A driver update puts fresh
// encoder files back while the ".off" copies are still there, so both can exist, and the ".off"
// copy is then the OLDER driver's file, which nothing loads.
//
// 2026-12-05, the dev PC: the Nov 29 driver put fresh files back next to the Nov 22 ".off" copies,
// so encoding had been on since then, and turning it off failed every time ("Access to the path
// ...nvEncodeAPI64.dll.off is denied"): the old copy was in the way, owned by TrustedInstaller with
// no access for administrators, and only the file being renamed had been taken ownership of. Now
// an old copy in the way is taken ownership of and removed first, the same way turning encoding
// back on already removed one.
//
// FIRST MATCH WINS, and the rule's name is the reason. Pure, so every rule is unit-tested
// (NvencToggleTests). Services/NvidiaGpuService.cs gathers the facts and does the file work.
// ════════════════════════════════════════════════════════════════════════════

namespace Systema.Core;

internal readonly record struct NvencDllFacts(
    /// <summary>The user is turning NVIDIA encoding off (false: turning it back on).</summary>
    bool TurningOff,
    /// <summary>The encoder file is in its normal place (e.g. nvEncodeAPI64.dll).</summary>
    bool ActiveExists,
    /// <summary>A renamed copy is there (e.g. nvEncodeAPI64.dll.off).</summary>
    bool OffExists);

internal enum NvencDllAction
{
    /// <summary>Nothing to do for this file.</summary>
    Nothing,
    /// <summary>Rename the encoder file to ".off".</summary>
    RenameToOff,
    /// <summary>Remove the older ".off" copy (taking ownership of it first), then rename the encoder file to ".off".</summary>
    ClearOldCopyThenRename,
    /// <summary>Rename the ".off" copy back to its normal name.</summary>
    RenameBack,
    /// <summary>Remove the older ".off" copy (taking ownership of it first) and keep the newer encoder file.</summary>
    RemoveOldCopy,
}

internal readonly record struct NvencDllDecision(NvencDllAction Action, string Rule);

internal static class NvencDllRules
{
    private sealed record Rule(string Name, Func<NvencDllFacts, bool> Applies, NvencDllAction Action);

    /// <summary>
    /// FIRST MATCH WINS, for each encoder file (64-bit and 32-bit):
    ///   Turning off
    ///   1. The encoder file isn't there                  → nothing (already off, or not installed)
    ///   2. An older renamed copy is in the way           → remove it first (it's a previous driver's
    ///                                                      file), then rename
    ///   3. Turning off                                   → rename to ".off"
    ///   Turning on
    ///   4. Nothing was renamed                           → nothing (already on)
    ///   5. A driver update already put a newer file back → remove the older renamed copy; never move
    ///                                                      it back over the newer driver's file
    ///   6. Turning on                                    → rename back
    /// </summary>
    private static readonly Rule[] Rules =
    {
        new("Turning off: the encoder file isn't there",                  f =>  f.TurningOff && !f.ActiveExists,              NvencDllAction.Nothing),
        new("Turning off: an older renamed copy is in the way",           f =>  f.TurningOff && f.OffExists,                  NvencDllAction.ClearOldCopyThenRename),
        new("Turning off",                                                f =>  f.TurningOff,                                 NvencDllAction.RenameToOff),
        new("Turning on: nothing was renamed",                            f => !f.TurningOff && !f.OffExists,                 NvencDllAction.Nothing),
        new("Turning on: a driver update already put a newer file back", f => !f.TurningOff && f.ActiveExists,               NvencDllAction.RemoveOldCopy),
        new("Turning on",                                                 _ => true,                                          NvencDllAction.RenameBack),
    };

    public static IEnumerable<string> RuleNames => Rules.Select(r => r.Name);

    public static NvencDllDecision Decide(NvencDllFacts f)
    {
        foreach (var rule in Rules)
            if (rule.Applies(f)) return new(rule.Action, rule.Name);
        return new(NvencDllAction.Nothing, "");   // unreachable: the last rule always applies
    }
}
