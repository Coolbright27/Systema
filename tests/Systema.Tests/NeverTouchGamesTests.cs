// NeverTouchGamesTests.cs
//
// #10  Launch Boost gave games started from a desktop shortcut (or a launcher stub) High CPU and
//      I/O priority, efficiency mode off and optionally Realtime GPU priority, re-applied every
//      300 ms: exactly what anti-cheat reads as tampering (Fortnite, BeamNG and Roblox closed over
//      it when Game Boost did the same, which is why that stopped in 0.7.282). The nap engine
//      could also nap a game, since a full-screen game minimizes on alt-tab. Neither touches a
//      game now: by name (Game Booster's list and anti-cheat) or by the library it's installed in.

using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Systema.Core;
using Systema.Services;
using Xunit;

namespace Systema.Tests;

public class NeverTouchGamesTests
{
    [Theory]
    [InlineData(@"D:\SteamLibrary\steamapps\common\Counter-Strike Global Offensive\game\bin\win64\cs2.exe")]
    [InlineData(@"C:\Program Files (x86)\Steam\steamapps\common\BeamNG.drive\Bin64\BeamNG.drive.x64.exe")]
    [InlineData(@"C:\XboxGames\Forza Horizon 5\Content\ForzaHorizon5.exe")]
    [InlineData(@"E:\Epic Games\Fortnite\FortniteGame\Binaries\Win64\FortniteClient-Win64-Shipping.exe")]
    [InlineData(@"C:\Riot Games\VALORANT\live\VALORANT.exe")]
    [InlineData(@"C:\Users\x\AppData\Local\Roblox\Versions\version-1a2b3c\RobloxPlayerBeta.exe")]
    [InlineData(@"C:\Program Files\Rockstar Games\Grand Theft Auto V\GTA5.exe")]
    [InlineData(@"C:\Program Files (x86)\Ubisoft\Ubisoft Game Launcher\games\Rainbow Six Siege\RainbowSix.exe")]
    public void GamesAreRecognisedByTheirLibraryOnAnyDrive(string path) =>
        Assert.True(GameProcesses.IsGamePath(path));

    [Theory]
    [InlineData(@"C:\Program Files (x86)\Epic Games\Launcher\Portal\Binaries\Win64\EpicGamesLauncher.exe")]
    [InlineData(@"C:\Riot Games\Riot Client\RiotClientServices.exe")]
    [InlineData(@"C:\Program Files\Rockstar Games\Launcher\Launcher.exe")]
    [InlineData(@"C:\Program Files (x86)\Steam\steam.exe")]
    [InlineData(@"C:\Program Files\Mozilla Firefox\firefox.exe")]
    [InlineData(@"C:\Users\x\AppData\Local\Discord\app-1.0.9\Discord.exe")]
    [InlineData(null)]
    [InlineData("")]
    public void LaunchersAndAppsAreNot(string? path) =>
        Assert.False(GameProcesses.IsGamePath(path));

    // ── Store installs (0.7.395) ────────────────────────────────────────────
    // The Store puts apps and games in WindowsApps, one folder per package, on any drive. Xbox (GDK)
    // games carry a MicrosoftGame.config there: the dev PC's Store copies of Fortnite, Roblox,
    // Minecraft and Among Us all do, and so does the Minecraft Launcher.

    [Theory]
    [InlineData(@"C:\Program Files\WindowsApps\Claude_18.19841.1.0_x64__pzs8sxrjxfjjc\app\claude.exe",
                @"C:\Program Files\WindowsApps\Claude_18.19841.1.0_x64__pzs8sxrjxfjjc")]
    [InlineData(@"D:\WindowsApps\Microsoft.GamingApp_2612.1001.25.0_x64__8wekyb3d8bbwe\XboxPcAppCE.exe",
                @"D:\WindowsApps\Microsoft.GamingApp_2612.1001.25.0_x64__8wekyb3d8bbwe")]
    [InlineData(@"C:\Program Files\WindowsApps\stray.exe", null)]
    [InlineData(@"C:\Program Files\Mozilla Firefox\firefox.exe", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void StoreInstallsAreFoundByTheirPackageFolder(string? path, string? package) =>
        Assert.Equal(package, GameProcesses.StorePackageRoot(path));

    /// <summary>Two fake Store packages in a scratch WindowsApps folder: a game (it has a
    /// MicrosoftGame.config) and an app. The caller deletes <c>Scratch</c>.</summary>
    private static (string Scratch, string Game, string App) FakeStorePackages()
    {
        string scratch = Path.Combine(Path.GetTempPath(), "systema-test-" + Guid.NewGuid().ToString("N"));
        string game    = Path.Combine(scratch, "WindowsApps", "Contoso.Game_1.0.0.0_x64__abc");
        string app     = Path.Combine(scratch, "WindowsApps", "Contoso.App_1.0.0.0_x64__abc");
        Directory.CreateDirectory(game);
        Directory.CreateDirectory(app);
        File.WriteAllText(Path.Combine(game, "MicrosoftGame.config"), "<Game/>");
        return (scratch, game, app);
    }

    [Fact]
    public void AStorePackageThatShipsAsAGame_IsAGame()
    {
        var (scratch, game, app) = FakeStorePackages();
        try
        {
            Assert.True(GameProcesses.IsStoreGame(Path.Combine(game, "Content", "Contoso.exe")));
            Assert.False(GameProcesses.IsStoreGame(Path.Combine(app, "Contoso.exe")));
            Assert.False(GameProcesses.IsStoreGame(@"C:\Program Files\Mozilla Firefox\firefox.exe"));
            Assert.False(GameProcesses.IsStoreGame(null));
        }
        finally { Directory.Delete(scratch, recursive: true); }
    }

    // One question for every feature (0.7.396): installed as a game by either route.
    [Fact]
    public void AGameInstall_IsALibraryFolderOrAStoreGamePackage()
    {
        var (scratch, game, app) = FakeStorePackages();
        try
        {
            Assert.True(GameProcesses.IsGameInstall(@"C:\XboxGames\Minecraft for Windows\Content\Minecraft.Windows.exe"));
            Assert.True(GameProcesses.IsGameInstall(@"D:\SteamLibrary\steamapps\common\Contoso\Contoso.exe"));
            Assert.True(GameProcesses.IsGameInstall(Path.Combine(game, "gamelaunchhelper.exe")));
            Assert.False(GameProcesses.IsGameInstall(Path.Combine(app, "Contoso.exe")));
            Assert.False(GameProcesses.IsGameInstall(@"C:\Program Files\Mozilla Firefox\firefox.exe"));
            Assert.False(GameProcesses.IsGameInstall(null));
        }
        finally { Directory.Delete(scratch, recursive: true); }
    }

    [Theory]
    [InlineData("RobloxPlayerBeta", true)]
    [InlineData("BeamNG.drive.x64", true)]
    [InlineData("EasyAntiCheat_EOS", true)]
    [InlineData("vgc", true)]
    [InlineData("javaw", false)]     // Minecraft AND every other Java app: not on the name alone
    [InlineData("firefox", false)]
    [InlineData("", false)]
    public void GamesAndAntiCheatAreRecognisedByName(string name, bool game) =>
        Assert.Equal(game, GameBoosterService.IsGameOrAntiCheatName(name));

    // ── Pinned in the source ────────────────────────────────────────────────

    private static string Read(params string[] parts)
    {
        string dir = AppContext.BaseDirectory;
        while (!Directory.Exists(Path.Combine(dir, "src", "Systema"))) dir = Directory.GetParent(dir)!.FullName;
        return File.ReadAllText(Path.Combine(new[] { dir }.Concat(parts).ToArray())).Replace("\r\n", "\n");
    }

    [Fact]
    public void LaunchBoostDecidesGamesThroughItsRules()
    {
        // By name (LaunchBoostNames) and by install folder (the first launch rule), both fed by the
        // engine. Nothing in ApplyLaunchBoost decides on its own: it only boosts what the rules chose.
        string lb = Read("src", "Systema", "Services", "TaskSleepService.LaunchBoost.cs");
        Assert.Matches(@"IsGame:\s+GameBoosterService\.IsGameOrAntiCheatName", lb);
        // By library folder or by Store game package (0.7.395), from one path lookup.
        Assert.Contains("var exePath = new Lazy<string?>(() => GetProcessImagePath(pid));", lb);
        Assert.Matches(@"InGameLibrary:\s+new\(\(\) => GameProcesses\.IsGameInstall\(exePath\.Value\)\)", lb);

        int apply = lb.IndexOf("private void ApplyLaunchBoost(", StringComparison.Ordinal);
        Assert.True(apply > 0);
        Assert.DoesNotContain("IsGamePath", lb[apply..]);
        Assert.DoesNotContain("IsGameOrAntiCheatName", lb[apply..]);
    }

    [Fact]
    public void TheNapEngineNeverNapsAGame()
    {
        string rules = Read("src", "Systema", "Services", "TaskSleepService.SkipRules.cs");
        var m = Regex.Match(rules, @"new\(""Game or anti-cheat"",\s*SkipTag\.(\w+)");
        Assert.True(m.Success, "the game skip rule is missing");
        Assert.Equal("Permanent", m.Groups[1].Value);   // no setting can switch it off

        // Ahead of every rule a user can change.
        Assert.True(rules.IndexOf("\"Game or anti-cheat\"", StringComparison.Ordinal)
                  < rules.IndexOf("SkipTag.UserSetting", StringComparison.Ordinal));

        string check = rules[rules.IndexOf("private bool IsGameProcess(Process proc)", StringComparison.Ordinal)..];
        Assert.Contains("GameBoosterService.IsGameOrAntiCheatName(proc.ProcessName)", check);
        // By library folder or Store game package, helpers included (0.7.397).
        Assert.Contains("GameProcesses.IsGameInstall(CachedImagePath(proc.Id))", check);
    }

    // ── Game Boost's RAM trim ───────────────────────────────────────────────

    private static GameBoosterService.TrimFacts Trim(int pid, string name, int gamePid = 0, string gameName = "Manual Boost",
                                                     int fgPid = 0, string? path = null) =>
        new(pid, name, gamePid, gameName, fgPid, new Lazy<string?>(() => path));

    [Fact]
    public void TheRamTrimRules_RunInThisOrder() => Assert.Equal(new[]
    {
        "System process", "The game being boosted", "The app in front", "Display, audio or graphics driver",
        "Voice chat, streaming or recording", "A game or its anti-cheat", "Installed in a game library",
    }, GameBoosterService.TrimSkipRuleNames.ToArray());

    // Voice chat and recording run alongside the game on purpose (audit #53, 0.7.384): trimmed, voice
    // crackled and recordings dropped frames while they paged back in. A browser is still trimmed.
    [Theory]
    [InlineData("Discord")]
    [InlineData("discordptb")]
    [InlineData("obs64")]
    [InlineData("Streamlabs Desktop")]
    [InlineData("ts3client_win64")]
    [InlineData("NVIDIA Share")]
    public void TheRamTrim_LeavesVoiceChatAndRecordingAlone(string name) =>
        Assert.Equal("Voice chat, streaming or recording", GameBoosterService.TrimSkipReason(Trim(1000, name)));

    [Fact]
    public void TheRamTrimNeverTouchesAGame()
    {
        // The boosted game by its PID, even when anti-cheat found it and it has no name ("Unknown Game").
        Assert.Equal("The game being boosted",
            GameBoosterService.TrimSkipReason(Trim(500, "FortniteClient-Win64-Shipping", gamePid: 500, gameName: "Unknown Game")));
        // A Manual Boost, or a game nobody could name: it's the app in front.
        Assert.Equal("The app in front", GameBoosterService.TrimSkipReason(Trim(600, "Contoso", fgPid: 600)));
        // Any other game, by name or by its library, and anti-cheat.
        Assert.Equal("A game or its anti-cheat", GameBoosterService.TrimSkipReason(Trim(700, "RobloxPlayerBeta")));
        Assert.Equal("A game or its anti-cheat", GameBoosterService.TrimSkipReason(Trim(701, "EasyAntiCheat_EOS")));
        Assert.Equal("Installed in a game library", GameBoosterService.TrimSkipReason(
            Trim(800, "ContosoHelper", path: @"D:\SteamLibrary\steamapps\common\Contoso\ContosoHelper.exe")));
        // What the trim is for still gets trimmed; what it always protected still is.
        Assert.Null(GameBoosterService.TrimSkipReason(Trim(900, "chrome", path: @"C:\Program Files\Google\Chrome\Application\chrome.exe")));
        Assert.Equal("Display, audio or graphics driver", GameBoosterService.TrimSkipReason(Trim(901, "dwm")));
        Assert.Equal("System process", GameBoosterService.TrimSkipReason(Trim(4, "System")));
    }

    // The Store copy of Roblox runs RobloxCrashHandler next to the player. No name list knows it,
    // and the Roblox folder on the library list is the website copy's, so the trim trimmed it.
    // Now everything in a Store game package is left alone, like everything in a library folder.
    [Fact]
    public void TheRamTrim_LeavesEveryProcessOfAStoreGameAlone()
    {
        var (scratch, game, app) = FakeStorePackages();
        try
        {
            Assert.Equal("Installed in a game library", GameBoosterService.TrimSkipReason(
                Trim(1000, "ContosoCrashHandler", path: Path.Combine(game, "ContosoCrashHandler.exe"))));
            Assert.Equal("Installed in a game library", GameBoosterService.TrimSkipReason(
                Trim(1001, "gamelaunchhelper", path: Path.Combine(game, "gamelaunchhelper.exe"))));
            // A Store app that isn't a game is still trimmed.
            Assert.Null(GameBoosterService.TrimSkipReason(
                Trim(1002, "ContosoNotes", path: Path.Combine(app, "ContosoNotes.exe"))));
        }
        finally { Directory.Delete(scratch, recursive: true); }

        string gb = Read("src", "Systema", "Services", "GameBoosterService.cs");
        Assert.Matches(@"new\(""Installed in a game library"",\s+f => GameProcesses\.IsGameInstall\(f\.ImagePath\.Value\)\)", gb);
    }

    [Fact]
    public void TheRamTrimOnlyReadsAPathWhenNothingElseDecided()
    {
        int reads = 0;
        var dwm = new GameBoosterService.TrimFacts(901, "dwm", 0, "Manual Boost", 0, new Lazy<string?>(() => { reads++; return null; }));
        GameBoosterService.TrimSkipReason(dwm);
        Assert.Equal(0, reads);
    }

    [Fact]
    public void TheRamTrimDecidesThroughItsRules()
    {
        string gb = Read("src", "Systema", "Services", "GameBoosterService.cs");
        int apply = gb.IndexOf("private void ApplyBoostOptions(string gameName)", StringComparison.Ordinal);
        int end   = gb.IndexOf("// 3. Suppress notifications", apply, StringComparison.Ordinal);
        Assert.True(apply > 0 && end > apply);
        string trim = gb[apply..end];
        Assert.Contains("TrimSkipReason(facts) != null", trim);
        Assert.Contains("_activeMatch?.Pid", trim);
        Assert.DoesNotContain("AntiCheatNames", trim);
        Assert.DoesNotContain("VsyncCriticalProcessNames.Contains", trim);
        Assert.DoesNotContain("proc.ProcessName.Equals(gameName", trim);
    }

    [Fact]
    public void TheLaunchBoostCardSaysGamesAreNeverTouched()
    {
        string view = Read("src", "Systema", "Views", "TaskSleepView.xaml");
        Assert.Contains("Games are never touched", view);
        Assert.DoesNotContain("then hands control back to Windows. Off by default.", view);
    }
}
