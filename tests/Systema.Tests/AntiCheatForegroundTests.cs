// AntiCheatForegroundTests.cs
//
// #9  With any anti-cheat loaded, detection rule 4 boosted WHATEVER was in front except Explorer.
//     PunkBuster and FACEIT start with Windows and Vanguard stays after a match, so browsing got a
//     full boost (Wi-Fi and Bluetooth off, charging paused). Now the thing in front has to look
//     like a game being played: it fills its monitor with no title bar, and it isn't a browser,
//     player, slideshow, chat app, remote desktop or launcher.

using System;
using System.IO;
using Systema.Services;
using Xunit;

namespace Systema.Tests;

public class AntiCheatForegroundTests
{
    [Fact]
    public void AWindowCoveringItsMonitorCounts()
    {
        // Exclusive / borderless full screen on a 1920x1080 monitor.
        Assert.True(GameBoosterService.CoversMonitor(0, 0, 1920, 1080, 0, 0, 1920, 1080));
        // On a second monitor to the right.
        Assert.True(GameBoosterService.CoversMonitor(1920, 0, 4480, 1440, 1920, 0, 4480, 1440));
        // A window one pixel larger all round still covers it.
        Assert.True(GameBoosterService.CoversMonitor(-1, -1, 1921, 1081, 0, 0, 1920, 1080));
    }

    [Fact]
    public void AnOrdinaryWindowDoesNot()
    {
        // Maximized with a visible taskbar: the bottom stops at the work area.
        Assert.False(GameBoosterService.CoversMonitor(-8, -8, 1928, 1040, 0, 0, 1920, 1080));
        Assert.False(GameBoosterService.CoversMonitor(100, 100, 900, 700, 0, 0, 1920, 1080));
    }

    [Fact]
    public void OnlyAFullScreenCaptionlessNonAppCountsAsAGame()
    {
        Assert.True (GameBoosterService.LooksLikeGameWindow(coversMonitor: true,  maximized: false, hasCaption: false, "SomeNewGame"));
        Assert.False(GameBoosterService.LooksLikeGameWindow(coversMonitor: false, maximized: false, hasCaption: false, "SomeNewGame"));   // windowed
        Assert.False(GameBoosterService.LooksLikeGameWindow(coversMonitor: true,  maximized: true,  hasCaption: false, "SomeNewGame"));   // a maximized window
        Assert.False(GameBoosterService.LooksLikeGameWindow(coversMonitor: true,  maximized: false, hasCaption: true,  "SomeNewGame"));   // has a title bar
    }

    [Theory]
    [InlineData("chrome")]          // a full-screen YouTube video
    [InlineData("msedge")]
    [InlineData("firefox")]
    [InlineData("vlc")]
    [InlineData("POWERPNT")]        // a slideshow
    [InlineData("Discord")]
    [InlineData("mstsc")]           // remote desktop
    [InlineData("explorer")]
    [InlineData("steamwebhelper")]  // Steam's Big Picture / store
    [InlineData("Systema")]
    public void FullScreenAppsThatArentGamesNeverCount(string process) =>
        Assert.False(GameBoosterService.LooksLikeGameWindow(coversMonitor: true, maximized: false, hasCaption: false, process));

    [Fact]
    public void RuleFourRequiresAGameLikeWindow()
    {
        string dir = AppContext.BaseDirectory;
        while (!Directory.Exists(Path.Combine(dir, "src", "Systema"))) dir = Directory.GetParent(dir)!.FullName;
        string src = File.ReadAllText(Path.Combine(dir, "src", "Systema", "Services", "GameBoosterService.cs"));
        Assert.Contains("if (antiCheat && fgPid != 0 && IsGameLikeForeground(fgName))", src);
        Assert.DoesNotContain("!fgName.Equals(\"explorer\", StringComparison.OrdinalIgnoreCase))\n                return new GameMatch(UnknownGameName",
                              src.Replace("\r\n", "\n"));
    }
}
