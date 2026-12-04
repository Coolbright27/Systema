// ════════════════════════════════════════════════════════════════════════════
// GameStartRules.cs  ·  Game Boost starts when a game starts, as ordered rules
// ════════════════════════════════════════════════════════════════════════════
//
// Game Boost used to start when a game's window came to the front: on the dev PC that was 16 to
// 33 seconds after the click (Roblox, Fortnite), so the whole load ran without "Raise game
// priority" and the rest. Now it listens for Windows' "a process started" event and starts the
// moment a game it knows starts (0.7.398). The window check stays as the fallback, and when the
// fallback is what caught a game, the log says so as an error, with how late the boost was.
//
//   StartRules     — is this new process a game starting? FIRST MATCH WINS:
//     1. No name
//     2. Anti-cheat, not the game
//     3. Known only by its window title   (javaw is Minecraft and every other Java app; the
//                                          window check reads the title and decides)
//     4. A game Game Boost knows          → start the boost
//     5. Not a game Game Boost knows
//     Only the names Game Boost's window check already knows count: by folder, Steam's games
//     folder also holds Wallpaper Engine, Blender and the like, which would get full boosts.
//
//   Watch          — a boost that started with the game: has it come up on screen yet?
//                    It ends if the game hasn't come up within ComeUpWithin.
//
//   FallbackRules  — the window check started a boost itself: was the start missed? FIRST
//                    MATCH WINS: not watching · seen starting but held back · start time
//                    unreadable · already running before · known only by its title · caught on
//                    time · missed at launch (an error in the log).
//   SeenLate       — the watcher caught the game, but late (also an error in the log).
//
// Pure, so every rule is unit-tested (GameStartRulesTests).
//
// RELATED FILES
//   Services/GameBoosterService.cs — the start watcher, CheckRunningGames and the log lines
// ════════════════════════════════════════════════════════════════════════════

namespace Systema.Core;

/// <summary>What the start rules know about a process that just started.</summary>
internal readonly record struct GameStartFacts(string Name, bool IsAntiCheat, bool KnownOnlyByTitle, bool KnownGame);

internal enum GameStartAction
{
    /// <summary>Not a game starting: the window check still runs as before.</summary>
    Leave,
    /// <summary>A game Game Boost knows just started: boost it now.</summary>
    StartBoost,
}

internal readonly record struct GameStartDecision(GameStartAction Action, string Rule);

/// <summary>A boost that started with its game, waiting for the game to come up on screen.</summary>
internal enum LaunchWatch
{
    /// <summary>Not up yet, still inside the wait.</summary>
    StillWaiting,
    /// <summary>The game is on screen: its launch is done.</summary>
    CameUp,
    /// <summary>It never came up in time: end the boost.</summary>
    NeverCameUp,
}

/// <summary>What the window check's own boost start says about the start watcher.</summary>
internal enum FallbackVerdict
{
    /// <summary>Nothing to report.</summary>
    Fine,
    /// <summary>Worth a line in the log, not a fault.</summary>
    Note,
    /// <summary>The start watcher missed a game it should have caught: an error in the log.</summary>
    Missed,
}

internal readonly record struct FallbackDecision(FallbackVerdict Verdict, string Rule);

/// <summary>What's known when the window check, not the start watcher, started a boost.</summary>
internal readonly record struct FallbackFacts(
    /// <summary>When Game Boost started watching for game starts (UTC); null when it isn't.</summary>
    DateTime? WatchingSince,
    /// <summary>The watcher saw this game start but didn't boost it then (Game Booster was off, you'd
    /// turned the boost off for this game, or another boost was running).</summary>
    bool SeenStarting,
    /// <summary>When the game's process started (UTC); null when it can't be read.</summary>
    DateTime? GameStarted,
    /// <summary>When the window check started the boost (UTC).</summary>
    DateTime BoostStarted,
    bool KnownOnlyByTitle);

internal static class GameStartRules
{
    /// <summary>A game whose boost started with it has this long to come up on screen.</summary>
    public static readonly TimeSpan ComeUpWithin = TimeSpan.FromMinutes(2);

    /// <summary>A boost the window check started this long after the game started was late.</summary>
    public static readonly TimeSpan LateAfter = TimeSpan.FromSeconds(10);

    private sealed record StartRule(string Name, Func<GameStartFacts, bool> Applies, GameStartAction Action);

    private static readonly StartRule[] Starts =
    {
        new("No name",                       f => string.IsNullOrEmpty(f.Name), GameStartAction.Leave),
        new("Anti-cheat, not the game",      f => f.IsAntiCheat,                GameStartAction.Leave),
        new("Known only by its window title", f => f.KnownOnlyByTitle,          GameStartAction.Leave),
        new("A game Game Boost knows",       f => f.KnownGame,                  GameStartAction.StartBoost),
        new("Not a game Game Boost knows",   _ => true,                         GameStartAction.Leave),
    };

    /// <summary>The start rule names, in order (pinned by GameStartRulesTests).</summary>
    public static IEnumerable<string> StartRuleNames => Starts.Select(r => r.Name);

    public static GameStartDecision AtStart(GameStartFacts f)
    {
        foreach (var rule in Starts)
            if (rule.Applies(f)) return new(rule.Action, rule.Name);
        return new(GameStartAction.Leave, "");   // unreachable: the last rule always applies
    }

    /// <summary>The watcher itself was late: it saw the game start more than <see cref="LateAfter"/>
    /// after it did (Windows delivers the event late when it's very busy).</summary>
    public static bool SeenLate(TimeSpan sinceGameStarted) => sinceGameStarted > LateAfter;

    /// <summary>Where a boost that started with its game stands.</summary>
    public static LaunchWatch Watch(bool onScreen, TimeSpan sinceGameStarted) =>
        onScreen                          ? LaunchWatch.CameUp
      : sinceGameStarted > ComeUpWithin   ? LaunchWatch.NeverCameUp
      :                                     LaunchWatch.StillWaiting;

    private sealed record FallbackRule(string Name, Func<FallbackFacts, bool> Applies, FallbackVerdict Verdict);

    private static readonly FallbackRule[] Fallbacks =
    {
        // The watcher couldn't start; that was logged as an error once, when it failed.
        new("Not watching for game starts",          f => f.WatchingSince is null,                                FallbackVerdict.Fine),
        new("Seen starting, boost held back",        f => f.SeenStarting,                                         FallbackVerdict.Note),
        new("Its start time can't be read",          f => f.GameStarted is null,                                  FallbackVerdict.Fine),
        new("Already running before Systema watched", f => f.GameStarted < f.WatchingSince,                       FallbackVerdict.Note),
        new("Known only by its window title",        f => f.KnownOnlyByTitle,                                     FallbackVerdict.Note),
        new("Caught on time",                        f => f.BoostStarted - f.GameStarted!.Value <= LateAfter,     FallbackVerdict.Fine),
        new("Missed at launch",                      _ => true,                                                   FallbackVerdict.Missed),
    };

    /// <summary>The fallback rule names, in order (pinned by GameStartRulesTests).</summary>
    public static IEnumerable<string> FallbackRuleNames => Fallbacks.Select(r => r.Name);

    public static FallbackDecision AtFallback(FallbackFacts f)
    {
        foreach (var rule in Fallbacks)
            if (rule.Applies(f)) return new(rule.Verdict, rule.Name);
        return new(FallbackVerdict.Fine, "");   // unreachable: the last rule always applies
    }
}
