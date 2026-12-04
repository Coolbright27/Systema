using Systema.Core;

namespace Systema.Tests;

/// <summary>
/// Game Boost's "Raise game priority" (0.7.385; on by default since 0.7.390): whether to raise anything, and
/// which processes are the real game. Never a launcher or an anti-cheat: the user remembered the
/// old option (0.7.281) hitting those, and the record says anti-cheat force-closed games it touched.
/// </summary>
public class GamePriorityRulesTests
{
    // ── Whether to raise anything ───────────────────────────────────────────

    [Fact]
    public void SessionRules_AreInThisOrder() =>
        Assert.Equal(new[] { "Raise game priority is off", "Not sure which process is the game", "The game is known" },
                     GamePriorityRules.SessionRuleNames);

    [Theory]
    [InlineData(false, 1234, false, "Raise game priority is off")]
    [InlineData(true,  0,    false, "Not sure which process is the game")]   // Manual Boost, or an unnamed game
    [InlineData(true,  1234, true,  "The game is known")]
    public void RaisesOnlyWhenOnAndTheGameIsKnown(bool on, int pid, bool raise, string rule) =>
        Assert.Equal(new GamePrioritySessionDecision(raise, rule),
                     GamePriorityRules.DecideSession(new GamePrioritySessionFacts(on, pid)));

    // ── Which processes are the game ────────────────────────────────────────

    [Fact]
    public void ProcessRules_AreInThisOrder() =>
        Assert.Equal(new[]
        {
            "An anti-cheat", "A launcher", "A crash reporter or helper", "The game",
            "Another copy of the game's program", "Started by the game, from its folder", "Not part of the game",
        }, GamePriorityRules.ProcessRuleNames);

    private static GameProcessDecision P(bool game = false, bool same = false, bool child = false, bool inFolder = false,
                                         bool antiCheat = false, bool launcher = false, bool helper = false) =>
        GamePriorityRules.DecideProcess(new GameProcessFacts(game, same, child, inFolder, antiCheat, launcher, helper));

    [Fact]
    public void TheGame_IsRaised() => Assert.Equal(new GameProcessDecision(true, "The game"), P(game: true));

    // Even when Game Boost's detection named it as the game, an anti-cheat or launcher is never raised.
    [Fact]
    public void NeverTheAntiCheatOrLauncher_EvenIfDetectedAsTheGame()
    {
        Assert.Equal(new GameProcessDecision(false, "An anti-cheat"), P(game: true, antiCheat: true));
        Assert.Equal(new GameProcessDecision(false, "A launcher"),    P(game: true, launcher: true));
    }

    [Fact]
    public void TheGamesOwnProcesses_AreRaised()
    {
        Assert.Equal(new GameProcessDecision(true, "Another copy of the game's program"), P(same: true));
        Assert.Equal(new GameProcessDecision(true, "Started by the game, from its folder"), P(child: true, inFolder: true));
    }

    [Fact]
    public void AnythingElse_IsLeftAlone()
    {
        Assert.Equal(new GameProcessDecision(false, "Not part of the game"), P(child: true));          // started by it, elsewhere
        Assert.Equal(new GameProcessDecision(false, "A crash reporter or helper"), P(child: true, inFolder: true, helper: true));
        Assert.Equal(new GameProcessDecision(false, "Not part of the game"), P());
    }

    // ── Names ───────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("FortniteClient-Win64-Shipping_EAC_EOS")]
    [InlineData("EasyAntiCheat_EOS")]
    [InlineData("BEService")]
    [InlineData("vgc")]
    public void AntiCheatNames(string name) => Assert.True(GamePriorityRules.IsAntiCheatName(name));

    [Theory]
    [InlineData("FortniteLauncher")]
    [InlineData("steam")]
    [InlineData("EpicGamesLauncher")]
    [InlineData("RiotClientServices")]
    [InlineData("PlayGTAV")]
    public void LauncherNames(string name) => Assert.True(GamePriorityRules.IsLauncherName(name));

    [Theory]
    [InlineData("CrashReportClient")]
    [InlineData("UnrealCEFSubProcess")]
    [InlineData("UnityCrashHandler64")]
    public void HelperNames(string name) => Assert.True(GamePriorityRules.IsHelperName(name));

    [Theory]
    [InlineData("FortniteClient-Win64-Shipping")]
    [InlineData("RobloxPlayerBeta")]
    [InlineData("BeamNG.drive.x64")]
    [InlineData("javaw")]
    public void RealGames_AreNoneOfThose(string name)
    {
        Assert.False(GamePriorityRules.IsAntiCheatName(name));
        Assert.False(GamePriorityRules.IsLauncherName(name));
        Assert.False(GamePriorityRules.IsHelperName(name));
    }

    [Theory]
    [InlineData(@"D:\Games\Contoso\Binaries\Contoso.exe",       @"D:\Games\Contoso",  true)]
    [InlineData(@"D:\Games\Contoso\Contoso.exe",                @"D:\Games\Contoso\", true)]
    [InlineData(@"D:\Games\ContosoOther\Contoso.exe",           @"D:\Games\Contoso",  false)]   // not a prefix match
    [InlineData(null,                                           @"D:\Games\Contoso",  false)]
    public void InFolder(string? file, string? folder, bool inside) => Assert.Equal(inside, GamePriorityRules.InFolder(file, folder));

    // ── Keeping it raised (once a second while the boost lasts) ─────────────

    [Fact]
    public void KeepRules_AreInThisOrder() =>
        Assert.Equal(new[] { "It closed", "Still at High", "Moved off High" }, GamePriorityRules.KeepRuleNames);

    [Theory]
    [InlineData(true,  true,  "LetGo",      "It closed")]        // closed wins: nothing to keep
    [InlineData(true,  false, "LetGo",      "It closed")]
    [InlineData(false, true,  "Leave",      "Still at High")]    // nothing is written
    [InlineData(false, false, "RaiseAgain", "Moved off High")]   // Minecraft at the front: Normal
    public void TheKeeper_PutsHighBackOnlyWhenItMoved(bool closed, bool atHigh, string action, string rule)
    {
        var d = GamePriorityRules.DecideKeep(new GameKeepFacts(closed, atHigh));
        Assert.Equal((action, rule), (d.Action.ToString(), d.Rule));
    }
}
