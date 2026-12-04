// AppFamilyTests.cs
//
// 0.7.395  The engine wakes an app's helpers along with it by matching the start of their names.
//          Start opens the Xbox app as XboxPcAppCE, so its helper XboxPcAppFT (the app's own COM
//          server, napped for days on the dev PC) and its tray icon never matched and stayed napped
//          while the app was open. Every piece of the Xbox app is now one family.

using Systema.Services;
using Xunit;

namespace Systema.Tests;

public class AppFamilyTests
{
    private static bool SameApp(string inFront, string other) =>
        TaskSleepService.IsAppFamilyMatch(other, TaskSleepService.GetAppFamilyBaseName(inFront));

    [Theory]
    [InlineData("XboxPcAppCE")]   // what Start opens
    [InlineData("XboxPcApp")]
    [InlineData("XboxPcTray")]    // the tray icon's menu
    [InlineData("XboxPcAppFT")]
    public void TheXboxAppsPieces_WakeTogether(string inFront)
    {
        foreach (var piece in new[] { "XboxPcAppCE", "XboxPcApp", "XboxPcAppFT", "XboxPcTray", "XboxPcAppAdminServer" })
            Assert.True(SameApp(inFront, piece), $"{piece} should wake with {inFront}");
    }

    [Theory]
    [InlineData("XboxPcAppCE", "XboxGameBarWidgets", false)]   // Game Bar is its own app
    [InlineData("XboxPcAppCE", "Discord", false)]
    [InlineData("firefox", "XboxPcAppFT", false)]
    // The families that were there before still work.
    [InlineData("steam", "steamwebhelper", true)]
    [InlineData("EpicGamesLauncher", "EpicWebHelper", true)]
    [InlineData("Discord", "DiscordSystemHelper", true)]
    [InlineData("chrome", "chrome", true)]
    public void OtherFamilies_AreUnchanged(string inFront, string other, bool sameApp) =>
        Assert.Equal(sameApp, SameApp(inFront, other));
}
