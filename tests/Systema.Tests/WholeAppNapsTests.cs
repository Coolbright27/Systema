// WholeAppNapsTests.cs
//
// 0.7.397  Apps were often left half napped (the dev PC's log: "Background Nap: claude (+8 more)",
//          "Idle Nap: firefox (+8 more)" with the window's process still awake). Only minimized,
//          hidden and tray naps took the whole app, and only from the window's process down;
//          unused, idle and known-waster naps took one process at a time; an app's windowless
//          helpers napped on their own clocks while its window waited or was kept awake; idle was
//          asked of one process; and the hours a PC spent asleep counted as hours unused, so
//          waking it napped everything at once, in pieces. Now an app naps as a unit.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Systema.Core;
using Systema.Services.TaskSleep;
using Xunit;

namespace Systema.Tests;

public class WholeAppNapsTests
{
    // ── Where one app ends: Core/AppGroupRules.cs ───────────────────────────

    private static SameAppDecision Same(string child, string parent, bool family = false,
                                        string? childPath = null, string? parentPath = null) =>
        SameAppRules.Decide(new SameAppFacts(child, parent, family, new(() => childPath), new(() => parentPath)));

    [Fact]
    public void SameAppRules_RunInThisOrder() => Assert.Equal(
        new[] { "The same program", "The same app family", "Installed in the same place", "A different app" },
        SameAppRules.RuleNames.ToArray());

    // Made-up apps throughout (Contoso, Fabrikam): Smart App Control blocked this test build every
    // time while it spelled out real browser and chat app install paths.

    [Fact]
    public void AParentIsTheSameApp_ByProgramFamilyOrInstall()
    {
        Assert.Equal((true, "The same program"), (Same("contoso", "CONTOSO").SameApp, Same("contoso", "CONTOSO").Rule));
        Assert.Equal((true, "The same app family"), (Same("contosowebhelper", "contoso", family: true).SameApp,
                                                     Same("contosowebhelper", "contoso", family: true).Rule));
        var beside = Same("reporter", "contoso",
                          childPath:  @"C:\Apps\Contoso\reporter.exe",
                          parentPath: @"C:\Apps\Contoso\contoso.exe");
        Assert.Equal((true, "Installed in the same place"), (beside.SameApp, beside.Rule));
    }

    // An app opened from a link in another app runs as that app's child: the climb must stop
    // there, or napping the one naps the other with it.
    [Fact]
    public void AnAppAnotherAppStarted_IsADifferentApp()
    {
        var d = Same("contoso", "fabrikam",
                     childPath:  @"C:\Apps\Contoso\contoso.exe",
                     parentPath: @"C:\Apps\Fabrikam\fabrikam.exe");
        Assert.Equal((false, "A different app"), (d.SameApp, d.Rule));
    }

    [Theory]
    [InlineData(@"C:\Apps\Contoso\bin\web\part.exe", @"C:\Apps\Contoso\contoso.exe", true)]    // in a subfolder
    [InlineData(@"C:\Apps\Contoso\part.exe",         @"C:\Apps\Contoso\contoso.exe", true)]    // beside it
    [InlineData(@"C:\Apps\Contosoft\part.exe",       @"C:\Apps\Contoso\contoso.exe", false)]   // "Contoso" isn't "Contosoft"
    [InlineData(@"C:\Apps\Fabrikam\part.exe",        @"C:\Apps\Contoso\contoso.exe", false)]
    [InlineData(@"D:\Apps\part.exe",                 @"D:\contoso.exe",              false)]   // a drive's root is shared
    [InlineData(@"C:\Apps\Contoso\part.exe",         null,                           false)]
    [InlineData(null,                                @"C:\Apps\Contoso\contoso.exe", false)]
    public void InstalledInTheSamePlace(string? child, string? parent, bool same) =>
        Assert.Equal(same, SameAppRules.SameInstall(child, parent));

    [Fact]
    public void FoldersManyAppsShare_DontMakeOneApp()
    {
        foreach (var shared in new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.LocalApplicationData })
        {
            string root = Environment.GetFolderPath(shared);
            Assert.False(SameAppRules.SameInstall(Path.Combine(root, "Contoso", "contoso.exe"),
                                                  Path.Combine(root, "fabrikam.exe")));
        }
    }

    [Fact]
    public void ThePaths_AreOnlyReadWhenTheNamesDidntDecide()
    {
        int reads = 0;
        var facts = new SameAppFacts("contoso", "contoso", false, new(() => { reads++; return null; }), new(() => { reads++; return null; }));
        SameAppRules.Decide(facts);
        Assert.Equal(0, reads);
    }

    // ── Time asleep doesn't count: Core/NapClocks.cs ────────────────────────

    [Fact]
    public void OnlyAGapLongerThan30Seconds_IsTimeAway()
    {
        var t = new DateTime(2026, 12, 2, 18, 0, 0, DateTimeKind.Utc);
        Assert.Equal(TimeSpan.Zero, NapClocks.Away(t, t.AddSeconds(2.5)));
        Assert.Equal(TimeSpan.Zero, NapClocks.Away(t, t.AddSeconds(30)));
        Assert.Equal(TimeSpan.FromSeconds(31), NapClocks.Away(t, t.AddSeconds(31)));
        Assert.Equal(TimeSpan.FromHours(10), NapClocks.Away(t, t.AddHours(10)));
        Assert.Equal(TimeSpan.Zero, NapClocks.Away(t, t.AddHours(-1)));   // the clock went back
    }

    [Fact]
    public void AClockMovesOnByTheTimeAway()
    {
        var t = new DateTime(2026, 12, 2, 8, 0, 0, DateTimeKind.Utc);
        Assert.Equal(t.AddHours(10), NapClocks.MovedOn(t, TimeSpan.FromHours(10)));
        Assert.Null(NapClocks.MovedOn(null, TimeSpan.FromHours(10)));
        Assert.Equal("10 h 12 min", NapClocks.Describe(new TimeSpan(10, 12, 0)));
        Assert.Equal("4 min", NapClocks.Describe(TimeSpan.FromMinutes(4.5)));
        Assert.Equal("45 s", NapClocks.Describe(TimeSpan.FromSeconds(45)));
    }

    // ── The apps a pass sees: TaskSleep/AppGroups.cs ────────────────────────

    // explorer(10) → app(20) → renderer(21) → helper(22); app(20) → gpu(23); other(30)
    private static Lazy<ProcessTree> Tree() => new(() => new ProcessTree(new Dictionary<int, int>
    {
        [20] = 10, [21] = 20, [22] = 21, [23] = 20, [30] = 10,
    }));

    [Fact]
    public void AnAppIsItsTopProcessAndEverythingUnderIt()
    {
        int climbs = 0;
        var apps = new AppGroups(Tree(), pid => { climbs++; return pid is 21 or 22 or 23 ? 20 : pid; });

        Assert.Equal(20, apps.TopOf(22));
        Assert.Equal(20, apps.AppOf(22)[0]);                                 // the top process first
        Assert.Equal(new[] { 20, 21, 22, 23 }, apps.AppOf(22).OrderBy(x => x));
        Assert.Same(apps.AppOf(21), apps.AppOf(23));                        // one list per app
        Assert.Equal(new[] { 30 }, apps.AppOf(30));

        var cpu = new Dictionary<int, double> { [20] = 0.1, [21] = 0.2, [23] = 0.3, [30] = 5 };
        Assert.Equal(0.6, apps.CpuOf(22, cpu), 6);                          // the whole app, not the one process
        apps.TopOf(22);
        Assert.Equal(4, climbs);                                             // 22, 21, 23, 30: each climbed once
    }

    [Fact]
    public void TreeFrom_ListsTheTopFirst_AndSurvivesALoop()
    {
        var tree = Tree().Value;
        Assert.Equal(20, tree.TreeFrom(20)[0]);
        Assert.Equal(new[] { 20, 21, 22, 23 }, tree.TreeFrom(20).OrderBy(x => x));
        var looped = new ProcessTree(new Dictionary<int, int> { [2] = 1, [3] = 2, [1] = 3 });
        Assert.Equal(new[] { 1, 2, 3 }, looped.TreeFrom(1).OrderBy(x => x));
    }

    // ── The engine uses them ────────────────────────────────────────────────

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

    [Theory]
    [InlineData("private void NapMinimizedOrHidden(", "NapWholeApp(c, proc, maxThrottle: true);")]
    [InlineData("private void NapTray(",              "NapWholeApp(c, proc, maxThrottle: true);")]
    [InlineData("private void NapBackground(",        "NapWholeApp(c, proc, maxThrottle: false);")]
    [InlineData("private void NapIdle(",              "NapWholeApp(c, proc, maxThrottle: false);")]
    [InlineData("private void NapKnownWaster(",       "NapWholeApp(c, proc, maxThrottle: false);")]
    public void EveryNapRule_NapsTheWholeApp(string napAction, string call) =>
        Assert.Contains(call, Body(Read("Services", "TaskSleepService.NapTriggers.cs"), napAction));

    [Fact]
    public void IdleIsAskedOfTheWholeApp()
    {
        string triggers = Read("Services", "TaskSleepService.NapTriggers.cs");
        string wait = Body(triggers, "private TriggerWait IdleWait(");
        Assert.Contains("c.Apps.CpuOf(p.Id, c.CpuMap)", wait);
        Assert.DoesNotContain("c.CpuMap.TryGetValue(p.Id", wait);
    }

    [Fact]
    public void AnAppsOtherProcesses_WaitForItsWindowsNap()
    {
        string triggers = Read("Services", "TaskSleepService.NapTriggers.cs");
        Assert.Contains("new(\"Naps with its app\", (c, p) =>", triggers);
        Assert.Contains("if (!c.WindowApps.Contains(p.Id) || c.MinimizedPids.Contains(p.Id) || c.TrayPids.Contains(p.Id)) return false;", triggers);

        string tick = Body(Read("Services", "TaskSleepService.cs"), "private void Tick()");
        Assert.Contains("if (IsNappableAppOwner(ownerPid, byId)) windowApps.UnionWith(apps.AppOf(ownerPid));", tick);
    }

    [Fact]
    public void BusyIsAskedOfTheWholeApp_OncePerApp()
    {
        string tick = Body(Read("Services", "TaskSleepService.cs"), "private void Tick()");
        Assert.Contains("var tree = apps.AppOf(ownerPid);", tick);
        Assert.Contains("!appsSeen.Add(apps.TopOf(ownerPid))", tick);
    }

    [Fact]
    public void TheNewProcessSweep_CoversEveryNappedApp()
    {
        string tick = Body(Read("Services", "TaskSleepService.cs"), "private void Tick()");
        int sweep = tick.IndexOf("// 6d. New-child sweep", StringComparison.Ordinal);
        int next  = tick.IndexOf("// 7. Re-enforce", sweep, StringComparison.Ordinal);
        Assert.True(sweep > 0 && next > sweep);
        string s = tick[sweep..next];
        Assert.Contains("NapAppProcesses(apps.AppOf(ownerPid), ownerPid,", s);
        Assert.Contains("maxThrottle: NapsWithEveryLever(_napBuckets.Get(ownerPid))", s);
        Assert.DoesNotContain("NapReason.Minimized", s);   // it used to sweep only minimized and tray naps
    }

    [Fact]
    public void TheClimb_StopsWhereADifferentAppBegins()
    {
        string svc   = Read("Services", "TaskSleepService.cs");
        string climb = Body(svc, "private int ResolveAppRootPid(");
        Assert.Contains("if (!IsSameApp(cproc, pproc)) break;", climb);
        Assert.Contains("SameAppRules.Decide(new SameAppFacts(", Body(svc, "private bool IsSameApp("));
    }

    [Fact]
    public void TheTick_MovesTheNapClocksOnAfterTimeAway()
    {
        string svc  = Read("Services", "TaskSleepService.cs");
        string tick = Body(svc, "private void Tick()");
        Assert.Contains("NapClocks.Away(lastPass, passAt)", tick);
        Assert.Contains("MoveNapClocksOn(away);", tick);

        string move = Body(svc, "private void MoveNapClocksOn(TimeSpan away)");
        foreach (var clock in new[] { "st.LastForegroundAt", "st.IdleSince", "st.OverThresholdSince",
                                      "_minimizeGraceSince", "_trayGraceSince", "_nextBriefWakeAt", "_trayNextBriefWakeAt" })
            Assert.Contains(clock, move);
    }
}
