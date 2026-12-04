// GameStartRulesTests.cs
//
// 0.7.398  Game Boost started when a game's window came to the front, 16 to 33 s after the click on
//          the dev PC, so the whole load ran without "Raise game priority" and the rest. Now it
//          starts when the game starts (Core/GameStartRules.cs), the window check stays as the
//          fallback, and a game the fallback had to catch is an error in the log.
//
//          And "Free up memory before the game loads" trimmed at every game start, with 22 of 32 GB
//          free. Now it trims only when more than 80% of memory is in use (Core/MemoryTrimRules.cs).

using System;
using System.IO;
using System.Linq;
using Systema.Core;
using Xunit;

namespace Systema.Tests;

public class GameStartRulesTests
{
    // ── Is this a game starting? ────────────────────────────────────────────

    [Fact]
    public void StartRules_RunInThisOrder() => Assert.Equal(new[]
    {
        "No name", "Anti-cheat, not the game", "Known only by its window title", "A game Game Boost knows",
        "Not a game Game Boost knows",
    }, GameStartRules.StartRuleNames.ToArray());

    private static GameStartDecision Start(string name, bool antiCheat = false, bool titleOnly = false, bool known = false) =>
        GameStartRules.AtStart(new GameStartFacts(name, antiCheat, titleOnly, known));

    [Fact]
    public void AGameGameBoostKnows_StartsItsBoost()
    {
        var d = Start("RobloxPlayerBeta", known: true);
        Assert.Equal((GameStartAction.StartBoost, "A game Game Boost knows"), (d.Action, d.Rule));
    }

    [Fact]
    public void AntiCheat_AndTitleOnlyNames_AndUnknownNames_DontStartOne()
    {
        // Anti-cheat starts before its game; javaw is Minecraft and every other Java app, so the
        // window check reads the title. Anything Game Boost doesn't know waits for the window too.
        Assert.Equal("Anti-cheat, not the game",       Start("EasyAntiCheat_EOS", antiCheat: true, known: true).Rule);
        Assert.Equal("Known only by its window title", Start("javaw", titleOnly: true, known: true).Rule);
        Assert.Equal("Not a game Game Boost knows",    Start("contoso").Rule);
        Assert.Equal("No name",                        Start("").Rule);
        foreach (var d in new[] { Start("EasyAntiCheat_EOS", antiCheat: true, known: true), Start("javaw", titleOnly: true, known: true), Start("contoso") })
            Assert.Equal(GameStartAction.Leave, d.Action);
    }

    // ── Waiting for the game to come up ─────────────────────────────────────

    [Fact]
    public void ABoostThatStartedWithItsGame_WaitsTwoMinutesForIt()
    {
        Assert.Equal(TimeSpan.FromMinutes(2), GameStartRules.ComeUpWithin);
        Assert.Equal(LaunchWatch.CameUp,       GameStartRules.Watch(onScreen: true,  TimeSpan.FromSeconds(16)));
        Assert.Equal(LaunchWatch.StillWaiting, GameStartRules.Watch(onScreen: false, TimeSpan.FromSeconds(30)));
        Assert.Equal(LaunchWatch.StillWaiting, GameStartRules.Watch(onScreen: false, TimeSpan.FromMinutes(2)));
        Assert.Equal(LaunchWatch.NeverCameUp,  GameStartRules.Watch(onScreen: false, TimeSpan.FromMinutes(2.1)));
    }

    [Fact]
    public void TheWatcherItself_IsLateAfter10Seconds()
    {
        Assert.Equal(TimeSpan.FromSeconds(10), GameStartRules.LateAfter);
        Assert.False(GameStartRules.SeenLate(TimeSpan.FromSeconds(1.2)));
        Assert.False(GameStartRules.SeenLate(TimeSpan.FromSeconds(10)));
        Assert.True(GameStartRules.SeenLate(TimeSpan.FromSeconds(11)));
    }

    // ── The fallback: what the window check's own start says ────────────────

    [Fact]
    public void FallbackRules_RunInThisOrder() => Assert.Equal(new[]
    {
        "Not watching for game starts", "Seen starting, boost held back", "Its start time can't be read",
        "Already running before Systema watched", "Known only by its window title", "Caught on time", "Missed at launch",
    }, GameStartRules.FallbackRuleNames.ToArray());

    private static readonly DateTime Watching = new(2026, 12, 3, 18, 0, 0, DateTimeKind.Utc);

    private static FallbackDecision Fallback(DateTime? gameStarted, double boostAfterSeconds, DateTime? watching = null,
                                             bool seen = false, bool titleOnly = false, bool notWatching = false) =>
        GameStartRules.AtFallback(new FallbackFacts(
            WatchingSince:    notWatching ? null : watching ?? Watching,
            SeenStarting:     seen,
            GameStarted:      gameStarted,
            BoostStarted:     (gameStarted ?? Watching).AddSeconds(boostAfterSeconds),
            KnownOnlyByTitle: titleOnly));

    [Fact]
    public void AGameTheWatcherMissed_IsAnErrorInTheLog()
    {
        var d = Fallback(Watching.AddMinutes(5), boostAfterSeconds: 16.8);
        Assert.Equal((FallbackVerdict.Missed, "Missed at launch"), (d.Verdict, d.Rule));
    }

    [Fact]
    public void EveryOtherWayTheWindowCheckStartsABoost_IsNotAnError()
    {
        var started = Watching.AddMinutes(5);
        Assert.Equal((FallbackVerdict.Fine, "Caught on time"),                        V(Fallback(started, boostAfterSeconds: 4)));
        Assert.Equal((FallbackVerdict.Note, "Seen starting, boost held back"),        V(Fallback(started, 30, seen: true)));
        Assert.Equal((FallbackVerdict.Note, "Known only by its window title"),        V(Fallback(started, 30, titleOnly: true)));
        Assert.Equal((FallbackVerdict.Note, "Already running before Systema watched"), V(Fallback(Watching.AddMinutes(-5), 600)));
        Assert.Equal((FallbackVerdict.Fine, "Its start time can't be read"),          V(Fallback(null, 30)));
        Assert.Equal((FallbackVerdict.Fine, "Not watching for game starts"),          V(Fallback(started, 30, notWatching: true)));

        static (FallbackVerdict, string) V(FallbackDecision d) => (d.Verdict, d.Rule);
    }

    // ── The memory trim: only when memory is short ──────────────────────────

    [Fact]
    public void MemoryTrimRules_RunInThisOrder() => Assert.Equal(
        new[] { "Memory use couldn't be read", "Memory is running low", "Memory is still low", "Enough memory free" },
        MemoryTrimRules.RuleNames.ToArray());

    [Theory]
    [InlineData(0,  false, "Memory use couldn't be read")]
    [InlineData(31, false, "Enough memory free")]           // the dev PC: 22 of 32 GB free
    [InlineData(80, false, "Enough memory free")]
    [InlineData(81, true,  "Memory is running low")]
    [InlineData(95, true,  "Memory is running low")]
    public void TheGameStartTrimRunsOnlyAbove80PercentInUse(int inUse, bool trim, string rule)
    {
        Assert.Equal(80, MemoryTrimRules.GameStartTrimAbovePercent);
        var d = MemoryTrimRules.Decide(new MemoryTrimFacts(inUse, MemoryTrimRules.GameStartTrimAbovePercent));
        Assert.Equal((trim, rule), (d.Trim, d.Rule));
    }

    // ── Wiring ──────────────────────────────────────────────────────────────

    private static string Read(params string[] parts)
    {
        string dir = AppContext.BaseDirectory;
        while (!Directory.Exists(Path.Combine(dir, "src", "Systema"))) dir = Directory.GetParent(dir)!.FullName;
        return File.ReadAllText(Path.Combine(new[] { dir, "src", "Systema" }.Concat(parts).ToArray())).Replace("\r\n", "\n");
    }

    private static string Body(string src, string signature)
    {
        int start = src.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(start >= 0, $"{signature} not found");
        int open = src.IndexOf('{', start), depth = 0;
        for (int i = open; i < src.Length; i++)
        {
            if (src[i] == '{') depth++;
            else if (src[i] == '}' && --depth == 0) return src[open..(i + 1)];
        }
        throw new InvalidOperationException($"unbalanced braces after {signature}");
    }

    private static string Booster() => Read("Services", "GameBoosterService.cs");

    [Fact]
    public void TheWatcherRunsWhileGameBoosterWatches_AndStopsOnTheWayOut()
    {
        string gb = Booster();
        Assert.Contains("StartGameStartWatcher();", Body(gb, "public void StartMonitoring(TrayService tray)"));
        Assert.Contains("StopGameStartWatcher();",  Body(gb, "public bool EndBoostForExit(string reason, TimeSpan budget)"));
        Assert.Contains("StopGameStartWatcher();",  Body(gb, "public async Task DeactivateForUpdateAsync()"));
    }

    [Fact]
    public void TheWatcher_ReadsTheRealName_AndDecidesThroughTheRules()
    {
        string handler = Body(Booster(), "private void OnProcessStartedForGames(");
        Assert.Contains("RunningApps.ImagePath(pid)", handler);            // the event's name can be cut to 15 characters
        Assert.Contains("GameStartRules.AtStart(new GameStartFacts(", handler);
        Assert.Contains("_gameStartsSeen[pid] = now;", handler);           // seen, even when the boost is held back
        Assert.Contains("CheckRunningGames(started)", handler);            // the same check every other start goes through
    }

    [Fact]
    public void AJustStartedGame_IsBoostedOnlyWhenNothingIsOnScreen_AndWatchedUntilItComesUp()
    {
        string check = Body(Booster(), "private void CheckRunningGames(GameMatch? startedGame)");
        Assert.Contains("if (detected == null && startedGame is { } justStarted && IsProcessAlive(justStarted.Pid))", check);
        Assert.Contains("GameStartRules.Watch(onScreen, sinceStart)", check);
        Assert.Contains("if (!gaveUp && detected == null && _boostActive", check);   // a game that never came up isn't held on to
        Assert.Contains("NoteHowTheBoostStarted(detected!.Value, startingNow);", check);
    }

    [Fact]
    public void AMissedOrLateStart_IsLoggedAsAnError()
    {
        string note = Body(Booster(), "private void NoteHowTheBoostStarted(GameMatch match, bool startedWithTheGame)");
        Assert.Contains("GameStartRules.AtFallback(new FallbackFacts(", note);
        Assert.Contains("case FallbackVerdict.Missed:", note);
        Assert.Contains("if (GameStartRules.SeenLate(after))", note);
        Assert.Equal(2, note.Split("_log.Error(").Length - 1);
    }

    [Fact]
    public void WhileALaunchedGameIsAwaited_TheFullCheckRunsEveryTick_AndEndingABoostStopsWaiting()
    {
        string gb = Booster();
        Assert.Contains("if (_waitingForLaunchedGame)", Body(gb, "private void FastForegroundGameCheck()"));
        Assert.Contains("_waitingForLaunchedGame = false;", Body(gb, "private Action? DeactivateBoost()"));
    }

    [Fact]
    public void TheTrim_AsksTheRules_AndTheCardSaysTheSameNumber()
    {
        string gb = Booster();
        Assert.Contains("var trimWhen    = MemoryTrimRules.Decide(new MemoryTrimFacts(memoryInUse, MemoryTrimRules.GameStartTrimAbovePercent));", gb);
        Assert.Contains("if (_settings.GameBoosterFreeMemory && trimWhen.Trim)", gb);
        Assert.Contains($"more than {MemoryTrimRules.GameStartTrimAbovePercent}% of your memory is in use",
                        Read("Views", "GameBoosterView.xaml"));
    }
}
