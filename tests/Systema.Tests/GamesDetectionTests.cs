// GamesDetectionTests.cs
//
// #8  "Games installed" only checked four launcher folders under C:\Program Files, so Game Pass,
//     Minecraft, the EA app, Ubisoft, GOG, Riot and Steam libraries on other drives read as "no
//     games", and Service cleanup / Auto Pilot disabled the Xbox services those games sign in
//     with. Detection now uses the registry, Store packages, every fixed drive and the installed
//     programs list, and the Xbox services Systema disabled for that reason come back.

using System;
using System.IO;
using Systema.Services;
using Xunit;

namespace Systema.Tests;

public class GamesDetectionTests
{
    [Theory]
    [InlineData("Microsoft.GamingServices_31.1.24001.0_x64__8wekyb3d8bbwe")]   // Game Pass / Xbox-app games
    [InlineData("Microsoft.MinecraftUWP_1.21.4401.0_x64__8wekyb3d8bbwe")]      // Minecraft (Bedrock)
    [InlineData("Microsoft.4297127D64EC6_1.4.4.0_x64__8wekyb3d8bbwe")]         // Minecraft Launcher
    public void GamingPackagesCount(string package) => Assert.True(GameBoosterService.IsGamingPackage(package));

    [Theory]
    [InlineData("Microsoft.GamingApp_2410.1001.15.0_x64__8wekyb3d8bbwe")]               // Xbox app: preinstalled
    [InlineData("Microsoft.XboxGamingOverlay_7.324.10141.0_x64__8wekyb3d8bbwe")]        // Game Bar: preinstalled
    [InlineData("Microsoft.MicrosoftSolitaireCollection_4.21.0.0_x64__8wekyb3d8bbwe")] // preinstalled
    [InlineData("king.com.CandyCrushSaga_1.0.0.0_x86__kgqvnymyfvs32")]                  // preinstalled bloat
    public void WhatWindowsPreinstallsDoesntCount(string package) => Assert.False(GameBoosterService.IsGamingPackage(package));

    [Theory]
    [InlineData("Steam App 730",  "Counter-Strike 2")]   // every Steam game, whatever drive its library is on
    [InlineData("{GUID}",         "Steam")]
    [InlineData("x",              "Epic Games Launcher")]
    [InlineData("x",              "Battle.net")]
    [InlineData("x",              "EA app")]
    [InlineData("x",              "Ubisoft Connect")]
    [InlineData("x",              "GOG GALAXY")]
    [InlineData("x",              "Riot Client")]
    [InlineData("x",              "VALORANT")]
    [InlineData("x",              "Rockstar Games Launcher")]
    [InlineData("x",              "Origin")]
    public void GameLaunchersInInstalledProgramsCount(string key, string name) =>
        Assert.True(GameBoosterService.IsGameUninstallEntry(key, name));

    [Theory]
    [InlineData("OriginLab", "Origin 2024")]          // data-analysis software, not EA's launcher
    [InlineData("x",         "Microsoft Office")]
    [InlineData("x",         "SteamVR Media Player")]
    [InlineData("x",         null)]
    public void OtherProgramsDont(string key, string? name) =>
        Assert.False(GameBoosterService.IsGameUninstallEntry(key, name));

    [Fact]
    public void TheScanNeverThrows()
    {
        // Result depends on the PC; it must just answer.
        _ = GameBoosterService.FindGamesSignal(includeOtherDrives: false);
        _ = GameBoosterService.FindGamesSignal(includeOtherDrives: true);
    }

    // ── Pinned in the source ────────────────────────────────────────────────

    private static string Read(params string[] parts)
    {
        string dir = AppContext.BaseDirectory;
        for (int i = 0; i < 8 && dir != null; i++)
        {
            string p = Path.Combine(dir, Path.Combine(parts));
            if (File.Exists(p)) return File.ReadAllText(p).Replace("\r\n", "\n");
            dir = Directory.GetParent(dir)?.FullName!;
        }
        throw new FileNotFoundException(string.Join('/', parts));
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

    private static readonly string Booster = Read("src", "Systema", "Services", "GameBoosterService.cs");
    private static readonly string Services = Read("src", "Systema", "Services", "ServiceControlService.cs");

    [Fact]
    public void NoLauncherPathIsHardCodedToDriveC()
    {
        string find = Body(Booster, "internal static string? FindGamesSignal(bool includeOtherDrives = true)");
        Assert.DoesNotContain(@"C:\", find);
        Assert.Contains("SpecialFolder.ProgramFiles", find);
        Assert.Contains("DriveInfo.GetDrives()", find);
        Assert.Contains("GamingServices", Booster);   // Game Pass's own service
    }

    [Fact]
    public void AnEarlyReadScansInsteadOfAnsweringNoGames()
    {
        // Auto Pilot's first check can read the flag before the startup scan finishes; "no games"
        // then was enough to disable the Xbox services. The quick scan skips other drives, which can
        // wake a sleeping hard disk, because the first read can come from the UI thread.
        string getter = Body(Booster, "public bool GamesInstalled");
        Assert.Contains("ScanForInstalledGames(quick: true)", getter);
        string scan = Body(Booster, "private bool ScanForInstalledGames(bool quick)");
        Assert.Contains("FindGamesSignal(includeOtherDrives: !quick)", scan);
    }

    [Fact]
    public void GamesInstalledLaterAreNoticedWithoutARestart()
    {
        string check = Body(Booster, "private void CheckRunningGames()");
        int rescan = check.IndexOf("ScanForInstalledGames()", StringComparison.Ordinal);
        int master = check.IndexOf("if (!_settings.GameBoosterEnabled) return;", StringComparison.Ordinal);
        Assert.True(rescan > 0 && rescan < master, "rescans even with Game Boost off: the Xbox-services decision needs it");
        Assert.Contains("GamesRescanInterval = TimeSpan.FromMinutes(30)", Booster);
    }

    [Fact]
    public void XboxServicesComeBackOnlyWhenSystemaDisabledThemAndTheUserDidnt()
    {
        string scan = Body(Booster, "private bool ScanForInstalledGames(bool quick)");
        Assert.Contains("if (found && !_settings.XboxServicesUserOverride)", scan);
        Assert.Contains("RestoreXboxServicesDisabledForNoGames()", scan);

        string fix = Body(Services, "public int RestoreXboxServicesDisabledForNoGames()");
        Assert.Contains("start != 4) continue;", fix);                             // only ones that are disabled
        Assert.Contains("if (!HasCapturedDefault(name) || IsUserChoice(name)) continue;", fix);   // Systema's doing, not the user's

        // Switching a service off by hand on the Services page marks it as the user's choice.
        Assert.Contains("MarkUserChoice(serviceName, disabled: true);", Body(Services, "public async Task<TweakResult> DisableServiceAsync(string serviceName)"));
        Assert.Contains("MarkUserChoice(serviceName, disabled: false);", Body(Services, "public async Task<TweakResult> EnableServiceAsync(string serviceName)"));
    }
}
