// ════════════════════════════════════════════════════════════════════════════
// GamePriorityRules.cs  ·  "Raise game priority": whether to, and which processes are the game
// ════════════════════════════════════════════════════════════════════════════
//
// Game Boost's "Raise game priority" (on by default since 0.7.390, with a warning) is the ONE
// place Systema changes a game process. 0.7.281 raised every game's priority and anti-cheat
// force-closed Fortnite (EAC), BeamNG and Roblox, so 0.7.282 removed it. The user asked for it
// back on 2026-11-29, aimed at the real game process (or processes) and never its launcher or
// anti-cheat. These rules decide that, and what the keeper does each second while the boost
// lasts; Services/GamePriorityService.cs gathers the facts and does what they say.
//
// FIRST MATCH WINS, and the rule's name is the reason (logged). Pure, so every rule is
// unit-tested (GamePriorityRulesTests).
// ════════════════════════════════════════════════════════════════════════════

namespace Systema.Core;

/// <summary>What's known when a boost starts.</summary>
internal readonly record struct GamePrioritySessionFacts(
    /// <summary>The "Raise game priority" option is on.</summary>
    bool OptionOn,
    /// <summary>The detected game's process, or 0 when there isn't one to name: a Manual Boost, or
    /// a game anti-cheat found but couldn't name.</summary>
    int GamePid);

internal readonly record struct GamePrioritySessionDecision(bool Raise, string Rule);

/// <summary>What's known about one running process when the game's processes are picked.</summary>
internal readonly record struct GameProcessFacts(
    /// <summary>The process Game Boost detected as the game.</summary>
    bool IsTheGame,
    /// <summary>Another process of the game's own program (the same file).</summary>
    bool SameProgramAsTheGame,
    /// <summary>The game started it.</summary>
    bool StartedByTheGame,
    /// <summary>Its file is in the game's folder (or below it).</summary>
    bool InGameFolder,
    bool IsAntiCheat,
    bool IsLauncher,
    /// <summary>A crash reporter, web helper or updater.</summary>
    bool IsHelper);

internal readonly record struct GameProcessDecision(bool Raise, string Rule);

/// <summary>What the keeper sees, once a second while the boost lasts, about one raised process.</summary>
internal readonly record struct GameKeepFacts(
    /// <summary>The process has closed.</summary>
    bool Closed,
    /// <summary>Its CPU priority is still High.</summary>
    bool AtHigh);

internal enum GameKeepAction { LetGo, Leave, RaiseAgain }

internal readonly record struct GameKeepDecision(GameKeepAction Action, string Rule);

internal static class GamePriorityRules
{
    // ── Whether to raise anything ─────────────────────────────────────────────

    private sealed record SessionRule(string Name, Func<GamePrioritySessionFacts, bool> Applies, bool Raise);

    /// <summary>
    /// FIRST MATCH WINS:
    ///   1. Raise game priority is off            → nothing
    ///   2. Not sure which process is the game    → nothing (never guess at a process)
    ///   3. The game is known                     → raise its processes
    /// </summary>
    private static readonly SessionRule[] SessionRules =
    {
        new("Raise game priority is off",         f => !f.OptionOn,      false),
        new("Not sure which process is the game", f => f.GamePid <= 0,   false),
        new("The game is known",                  _ => true,             true),
    };

    public static IEnumerable<string> SessionRuleNames => SessionRules.Select(r => r.Name);

    public static GamePrioritySessionDecision DecideSession(GamePrioritySessionFacts f)
    {
        foreach (var rule in SessionRules)
            if (rule.Applies(f)) return new(rule.Raise, rule.Name);
        return new(false, "");   // unreachable: the last rule always applies
    }

    // ── Which processes are the game ──────────────────────────────────────────

    private sealed record ProcessRule(string Name, Func<GameProcessFacts, bool> Applies, bool Raise);

    /// <summary>
    /// FIRST MATCH WINS:
    ///   1. An anti-cheat                           → leave (touching it is what gets a game closed)
    ///   2. A launcher                              → leave
    ///   3. A crash reporter or helper              → leave
    ///   4. The game                                → raise
    ///   5. Another copy of the game's program      → raise (games that run more than one)
    ///   6. Started by the game, from its folder    → raise (a game's own worker process)
    ///   7. Not part of the game                    → leave
    /// </summary>
    private static readonly ProcessRule[] ProcessRules =
    {
        new("An anti-cheat",                        f => f.IsAntiCheat,                          false),
        new("A launcher",                           f => f.IsLauncher,                           false),
        new("A crash reporter or helper",           f => f.IsHelper,                             false),
        new("The game",                             f => f.IsTheGame,                            true),
        new("Another copy of the game's program",   f => f.SameProgramAsTheGame,                 true),
        new("Started by the game, from its folder", f => f.StartedByTheGame && f.InGameFolder,   true),
        new("Not part of the game",                 _ => true,                                   false),
    };

    public static IEnumerable<string> ProcessRuleNames => ProcessRules.Select(r => r.Name);

    public static GameProcessDecision DecideProcess(GameProcessFacts f)
    {
        foreach (var rule in ProcessRules)
            if (rule.Applies(f)) return new(rule.Raise, rule.Name);
        return new(false, "");   // unreachable: the last rule always applies
    }

    // ── Keeping it raised ─────────────────────────────────────────────────────

    private sealed record KeepRule(string Name, Func<GameKeepFacts, bool> Applies, GameKeepAction Action);

    /// <summary>
    /// Once a second while the boost lasts, for each raised process. FIRST MATCH WINS:
    ///   1. It closed          → let it go
    ///   2. Still at High      → nothing to do (nothing is written)
    ///   3. Moved off High     → the game's levels again. Minecraft for Windows drops itself to
    ///                           Normal every time it comes to the front; this also brings down
    ///                           anything that put the game at Realtime.
    /// </summary>
    private static readonly KeepRule[] KeepRules =
    {
        new("It closed",      f => f.Closed,  GameKeepAction.LetGo),
        new("Still at High",  f => f.AtHigh,  GameKeepAction.Leave),
        new("Moved off High", _ => true,      GameKeepAction.RaiseAgain),
    };

    public static IEnumerable<string> KeepRuleNames => KeepRules.Select(r => r.Name);

    public static GameKeepDecision DecideKeep(GameKeepFacts f)
    {
        foreach (var rule in KeepRules)
            if (rule.Applies(f)) return new(rule.Action, rule.Name);
        return new(GameKeepAction.Leave, "");   // unreachable: the last rule always applies
    }

    // ── Names ─────────────────────────────────────────────────────────────────

    // Launchers and stores. Anything with "launcher" in its name counts too, which covers a game's
    // own (FortniteLauncher, PlayGTAV's Rockstar Launcher, MinecraftLauncher).
    private static readonly HashSet<string> LauncherNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "steam", "steamwebhelper", "steamservice", "EpicGamesLauncher", "EpicWebHelper",
        "Battle.net", "Agent", "RiotClientServices", "RiotClientUx", "RiotClientUxRender",
        "LeagueClient", "LeagueClientUx", "LeagueClientUxRender", "EADesktop", "EABackgroundService",
        "Origin", "OriginWebHelperService", "UbisoftConnect", "upc", "UplayWebCore", "GalaxyClient",
        "GalaxyClientService", "XboxPcApp", "GamingServices", "RockstarService", "PlayGTAV",
        "Overwolf", "CurseForge",
    };

    // Crash reporters, embedded browsers and updaters a game starts. Raising them does nothing for
    // the game, and they're not what the user asked to be boosted.
    private static readonly string[] HelperParts =
    {
        "CrashReport", "CrashHandler", "crashpad", "BugSplat", "ErrorReport", "WebHelper",
        "CEFSubProcess", "CefSharp", "Updater", "UnityCrashHandler",
    };

    // Anti-cheat beyond the names Game Boost detects it by (GameBoosterService.AntiCheatNames):
    // the game-side bootstrappers carry these in their file names (FortniteClient-..._EAC_EOS).
    private static readonly string[] AntiCheatParts =
    {
        "AntiCheat", "_EAC", "EasyAntiCheat", "BattlEye", "BEService", "vgc", "vgtray",
        "FACEIT", "PnkBstr", "nProtect", "GameGuard", "xhunter", "mhyprot",
    };

    public static bool IsLauncherName(string name) =>
        LauncherNames.Contains(name) || name.Contains("launcher", StringComparison.OrdinalIgnoreCase);

    public static bool IsHelperName(string name) =>
        HelperParts.Any(p => name.Contains(p, StringComparison.OrdinalIgnoreCase));

    public static bool IsAntiCheatName(string name) =>
        AntiCheatParts.Any(p => name.Contains(p, StringComparison.OrdinalIgnoreCase));

    /// <summary>True when <paramref name="file"/> sits in <paramref name="folder"/> or below it.</summary>
    public static bool InFolder(string? file, string? folder)
    {
        if (string.IsNullOrEmpty(file) || string.IsNullOrEmpty(folder)) return false;
        string f = folder.TrimEnd('\\') + "\\";
        return file.StartsWith(f, StringComparison.OrdinalIgnoreCase);
    }
}
