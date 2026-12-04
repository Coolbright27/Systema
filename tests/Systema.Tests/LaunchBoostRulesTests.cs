using System.IO;
using Systema.Core;

namespace Systema.Tests;

/// <summary>
/// Who gets a Launch Boost is two ordered rule lists in Core/LaunchBoostRules.cs (0.7.365). They
/// replaced if/return chains across four methods with no change in behaviour, so the order is pinned
/// here and every path the old code took has a case.
/// </summary>
public class LaunchBoostRulesTests
{
    // ── The facts, with the costly ones countable ───────────────────────────

    private sealed class Probe
    {
        public int NameLookups, AgeLookups, ShellLookups, PathLookups, StoreLookups, CommandLineLookups;
    }

    private static LaunchFacts Facts(Probe p, string? parent, bool boostable = true, int ppid = 42,
                                     bool parentBoosted = false, bool parentNapped = false,
                                     double parentAgeSeconds = 3600, bool shellStartedIt = false,
                                     bool inGameLibrary = false, bool storeApp = false,
                                     bool backgroundActivation = false) => new(
        Boostable: boostable,
        InGameLibrary: new(() => { p.PathLookups++; return inGameLibrary; }),
        ParentPid: ppid,
        ParentBoosted: parentBoosted,
        ParentNapped: new(() => parentNapped),
        ParentName: new(() => { p.NameLookups++; return parent; }),
        ParentAge: new(() => { p.AgeLookups++; return TimeSpan.FromSeconds(parentAgeSeconds); }),
        ParentStartedByShell: new(() => { p.ShellLookups++; return shellStartedIt; }),
        StoreApp: new(() => { p.StoreLookups++; return storeApp; }),
        BackgroundActivation: new(() => { p.CommandLineLookups++; return backgroundActivation; }));

    private static LaunchDecision Decide(LaunchFacts f) => LaunchBoostRules.Decide(f);

    // ── Order ───────────────────────────────────────────────────────────────

    [Fact]
    public void LaunchRules_RunInThisOrder()
    {
        Assert.Equal(new[]
        {
            "Installed in a game library",
            "Rides its parent's boost", "Parent is boosting, but this isn't an app", "Not an app", "No parent",
            "Started by a sleeping app", "Parent already gone", "A Store app you opened",
            "Started by a background host", "Opened from the shell",
            "Started by a command shell or script", "Opened through a launcher stub",
            "Started by a young background process", "Started by an app that's already running",
        }, LaunchBoostRules.RuleNames.ToArray());
    }

    [Fact]
    public void NameRules_RunInThisOrder()
    {
        Assert.Equal(new[]
        {
            "No name", "Systema itself", "Windows process", "Security software", "A game or its anti-cheat",
            "Command-line tool or background helper", "Systema's installer",
        }, LaunchBoostNames.RuleNames.ToArray());
    }

    // ── Every path ──────────────────────────────────────────────────────────

    [Theory]
    [InlineData("explorer", "Boost", "Opened from the shell")]
    [InlineData("EXPLORER", "Boost", "Opened from the shell")]
    [InlineData("svchost", "Skip", "Started by a background host")]
    [InlineData("taskhostw", "Skip", "Started by a background host")]
    [InlineData("powershell", "Skip", "Started by a command shell or script")]
    [InlineData("node", "Skip", "Started by a command shell or script")]
    [InlineData("Discord", "Skip", "Started by an app that's already running")]
    public void ByWhoStartedIt(string parent, string action, string rule)
    {
        var d = Decide(Facts(new Probe(), parent));
        Assert.Equal(action, d.Action.ToString());
        Assert.Equal(rule, d.Rule);
    }

    [Fact]
    public void AChildOfABoostingApp_RidesItsBoost_UnlessItIsAHelper()
    {
        Assert.Equal(LaunchAction.RideParentBoost, Decide(Facts(new Probe(), "firefox", parentBoosted: true)).Action);
        var helper = Decide(Facts(new Probe(), "firefox", boostable: false, parentBoosted: true));
        Assert.Equal(LaunchAction.Skip, helper.Action);
        Assert.Equal("Parent is boosting, but this isn't an app", helper.Rule);   // doesn't fall through
    }

    // Systema never changes a game process. A game known only by the library it's installed in is
    // skipped however it was started: from a shortcut, through a launcher stub, or by a launcher
    // that's boosting (Steam opened from Start, then the game Steam starts).
    [Fact]
    public void AGameInALibrary_IsNeverBoosted_HoweverItWasStarted()
    {
        var fromShell = Decide(Facts(new Probe(), "explorer", inGameLibrary: true));
        var riding    = Decide(Facts(new Probe(), "steam", parentBoosted: true, inGameLibrary: true));
        var viaStub   = Decide(Facts(new Probe(), "launcher", parentAgeSeconds: 2, shellStartedIt: true, inGameLibrary: true));
        foreach (var d in new[] { fromShell, riding, viaStub })
            Assert.Equal((LaunchAction.Skip, LaunchBoostRules.InGameLibraryRule), (d.Action, d.Rule));
        Assert.Equal("Installed in a game library", LaunchBoostRules.InGameLibraryRule);
    }

    // The path is only read for an app the name rules let through, and a helper or Windows process
    // skipped by name never pays for it.
    [Fact]
    public void TheLibraryCheck_OnlyReadsThePathForAnApp()
    {
        var p = new Probe();
        Assert.Equal("Not an app", Decide(Facts(p, "explorer", boostable: false, inGameLibrary: true)).Rule);
        Assert.Equal(0, p.PathLookups);

        p = new Probe();
        Assert.Equal("Opened from the shell", Decide(Facts(p, "explorer")).Rule);
        Assert.Equal(1, p.PathLookups);
    }

    [Fact]
    public void NeverBoosted_NoParent_SleepingParent_GoneParent()
    {
        Assert.Equal("Not an app",                Decide(Facts(new Probe(), "explorer", boostable: false)).Rule);
        Assert.Equal("No parent",                 Decide(Facts(new Probe(), "explorer", ppid: 0)).Rule);
        Assert.Equal("Started by a sleeping app", Decide(Facts(new Probe(), "explorer", parentNapped: true)).Rule);
        Assert.Equal("Parent already gone",       Decide(Facts(new Probe(), null)).Rule);
    }

    [Fact]
    public void AYoungParent_IsALauncherStubOnlyIfTheShellStartedIt()
    {
        var stub = Decide(Facts(new Probe(), "firefox", parentAgeSeconds: 2, shellStartedIt: true));
        Assert.Equal((LaunchAction.Boost, "Opened through a launcher stub"), (stub.Action, stub.Rule));

        var updater = Decide(Facts(new Probe(), "MicrosoftEdgeUpdate", parentAgeSeconds: 2, shellStartedIt: false));
        Assert.Equal((LaunchAction.Skip, "Started by a young background process"), (updater.Action, updater.Rule));

        // 20 s is the line
        Assert.Equal(LaunchAction.Skip, Decide(Facts(new Probe(), "firefox", parentAgeSeconds: 20, shellStartedIt: true)).Action);
    }

    // ── Store apps (0.7.395) ────────────────────────────────────────────────
    // Windows can open a Store desktop app through its shell host, sihost, which the background-host
    // rule skipped: the Claude app started that way on the dev PC never got a boost.

    [Fact]
    public void AStoreAppTheShellHostOpened_IsBoosted()
    {
        var d = Decide(Facts(new Probe(), "sihost", storeApp: true));
        Assert.Equal((LaunchAction.Boost, "A Store app you opened"), (d.Action, d.Rule));
        Assert.Equal(LaunchAction.Boost, Decide(Facts(new Probe(), "SIHOST", storeApp: true)).Action);
    }

    [Fact]
    public void BackgroundWorkFromTheShellHost_IsNotBoosted()
    {
        // A Store app Windows started as a server, and a program that isn't from the Store.
        var server  = Decide(Facts(new Probe(), "sihost", storeApp: true, backgroundActivation: true));
        var desktop = Decide(Facts(new Probe(), "sihost", storeApp: false));
        foreach (var d in new[] { server, desktop })
            Assert.Equal((LaunchAction.Skip, "Started by a background host"), (d.Action, d.Rule));
    }

    [Fact]
    public void AStoreAppOtherHostsStart_IsNotBoosted()
    {
        // The other hosts start Store apps for background work (the Xbox app's helper, Widgets).
        var d = Decide(Facts(new Probe(), "svchost", storeApp: true));
        Assert.Equal((LaunchAction.Skip, "Started by a background host"), (d.Action, d.Rule));
    }

    [Fact]
    public void AStoreGame_IsNeverBoosted()
    {
        var d = Decide(Facts(new Probe(), "sihost", inGameLibrary: true, storeApp: true));
        Assert.Equal((LaunchAction.Skip, LaunchBoostRules.InGameLibraryRule), (d.Action, d.Rule));
    }

    [Fact]
    public void TheStoreFacts_AreOnlyReadForWhatTheShellHostStarted()
    {
        var p = new Probe();
        Decide(Facts(p, "explorer", storeApp: true));
        Assert.Equal((0, 0), (p.StoreLookups, p.CommandLineLookups));   // other launches never pay for them

        p = new Probe();
        Decide(Facts(p, "sihost"));                                        // not from the Store: no command line read
        Assert.Equal((1, 0), (p.StoreLookups, p.CommandLineLookups));

        p = new Probe();
        Decide(Facts(p, "sihost", storeApp: true));
        Assert.Equal((1, 1), (p.StoreLookups, p.CommandLineLookups));
    }

    [Fact]
    public void BackgroundFlags_AreSeenOnlyAsArguments()
    {
        const string app = @"""C:\Program Files\WindowsApps\Contoso.App_1.0.0.0_x64__abc\Contoso.exe""";
        Assert.Equal(3, LaunchBoostRules.BackgroundActivationFlags.Length);
        foreach (string flag in LaunchBoostRules.BackgroundActivationFlags)
        {
            Assert.True(LaunchBoostRules.HasBackgroundFlag(app + " " + flag));
            Assert.True(LaunchBoostRules.HasBackgroundFlag(app + " " + flag.ToUpperInvariant() + "x"));
        }
        // The Xbox app's helper on the dev PC, exactly as Windows started it.
        Assert.True(LaunchBoostRules.HasBackgroundFlag(
            @"""C:\Program Files\WindowsApps\Microsoft.GamingApp_2612.1001.25.0_x64__8wekyb3d8bbwe\XboxPcAppFT.exe"" -Embedding"));
        // The Claude app you opened has none, and a flag inside a file name isn't one.
        Assert.False(LaunchBoostRules.HasBackgroundFlag(
            @"""C:\Program Files\WindowsApps\Claude_18.19841.1.0_x64__pzs8sxrjxfjjc\app\claude.exe"" "));
        Assert.False(LaunchBoostRules.HasBackgroundFlag(app + @" C:\notes\-Embedding.txt"));
        Assert.False(LaunchBoostRules.HasBackgroundFlag(""));
    }

    // The slow facts are only fetched when a rule gets that far, as the old if-chain did: a shell
    // launch never reads the parent's age or takes a process snapshot.
    [Fact]
    public void TheCostlyFacts_AreOnlyFetchedWhenNeeded()
    {
        var p = new Probe();
        Decide(Facts(p, "explorer"));
        Assert.Equal((1, 0, 0), (p.NameLookups, p.AgeLookups, p.ShellLookups));

        p = new Probe();
        Decide(Facts(p, "Discord"));                                        // old parent: age read, no snapshot
        Assert.Equal((1, 1, 0), (p.NameLookups, p.AgeLookups, p.ShellLookups));

        p = new Probe();
        Decide(Facts(p, "explorer", parentBoosted: true));                  // decided before any lookup
        Assert.Equal((0, 0, 0), (p.NameLookups, p.AgeLookups, p.ShellLookups));
    }

    // ── Names ───────────────────────────────────────────────────────────────

    private static readonly LaunchBoostNames.NameLists Lists = new(
        IsWindowsProcess:   n => n is "svchost" or "explorer",
        IsSecuritySoftware: n => n is "MsMpEng",
        IsGame:             Systema.Services.GameBoosterService.IsGameOrAntiCheatName);

    [Theory]
    [InlineData("",                        "No name")]
    [InlineData("Systema",                 "Systema itself")]
    [InlineData("svchost",                 "Windows process")]
    [InlineData("MsMpEng",                 "Security software")]
    // Games are never boosted: Roblox's anti-cheat closed it when its priority was changed
    // from outside (this test used to say Roblox WAS boosted).
    [InlineData("RobloxPlayerBeta",        "A game or its anti-cheat")]
    [InlineData("BeamNG.drive.x64",        "A game or its anti-cheat")]
    [InlineData("EasyAntiCheat_EOS",       "A game or its anti-cheat")]
    [InlineData("cmd",                     "Command-line tool or background helper")]
    [InlineData("MicrosoftEdgeUpdate",     "Command-line tool or background helper")]
    [InlineData("Systema_Setup_0.7.364",   "Systema's installer")]
    [InlineData("firefox",                 null)]
    [InlineData("javaw",                   null)]   // Minecraft OR any Java app: not a game on the name alone
    public void NeverBoostedNames(string name, string? reason) =>
        Assert.Equal(reason, LaunchBoostNames.NeverBoostReason(name, Lists));

    // ── The engine uses them ────────────────────────────────────────────────

    [Fact]
    public void Engine_DecidesThroughTheRules()
    {
        string dir = AppContext.BaseDirectory;
        while (!Directory.Exists(Path.Combine(dir, "src", "Systema"))) dir = Directory.GetParent(dir)!.FullName;
        string lb = File.ReadAllText(Path.Combine(dir, "src", "Systema", "Services", "TaskSleepService.LaunchBoost.cs"));
        Assert.Contains("LaunchBoostRules.Decide(new LaunchFacts(", lb);
        Assert.Contains("LaunchBoostNames.NeverBoostReason(name, BoostNameLists)", lb);
        // The Store facts: the package folder, and the command line Windows started it with. One
        // that can't be read counts as background work.
        Assert.Contains("StoreApp:             new(() => GameProcesses.StorePackageRoot(exePath.Value) != null)", lb);
        Assert.Contains("GetProcessCommandLine(pid) is not { } cmd || LaunchBoostRules.HasBackgroundFlag(cmd)", lb);
        // The old scattered checks are gone.
        foreach (var gone in new[] { "IsUserLaunch", "IsBoostableLaunch", "IsBoostableChild", "LaunchBoostExclusionExtras",
                                     "LaunchBoostBackgroundParents", "LaunchBoostShellParents" })
            Assert.DoesNotContain(gone, lb);
    }
}
