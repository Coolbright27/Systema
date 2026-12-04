// ServiceCleanupManualTests.cs
//
// #7  Service cleanup (and Auto Pilot) said it set services to Manual "so they only start when
//     something needs them", but wrote Disabled, which stops them starting at all. On other
//     people's PCs that broke scanning, the touch keyboard / emoji panel / IME, Mobile Hotspot,
//     Hyper-V and WSL networking, Cast, network discovery, Find my device, LTE and Phone Link.
//     Now it really sets Manual, puts the ones older versions disabled back to Manual, and never
//     stops a service that's in use. What it does with each service is an ordered rule list
//     (Core/ServiceCleanupRules.cs), and "is it done?" is asked of the same rules.

using System;
using System.IO;
using System.Linq;
using Systema.Core;
using Systema.Services;
using Xunit;

namespace Systema.Tests;

public class ServiceCleanupManualTests
{
    [Theory]
    [InlineData("stisvc")]              // scanners
    [InlineData("TabletInputService")]  // touch keyboard, emoji panel, IME
    [InlineData("SharedAccess")]        // Mobile Hotspot, Hyper-V / WSL NAT
    [InlineData("icssvc")]              // Mobile Hotspot
    [InlineData("WFDSConMgrSvc")]       // Cast / Miracast
    [InlineData("ssdpsrv")]             // network discovery
    [InlineData("lfsvc")]               // location, Find my device
    [InlineData("WwanSvc")]             // built-in LTE
    [InlineData("PhoneSvc")]            // Phone Link calls
    [InlineData("TapiSrv")]             // the built-in VPN's dependency
    [InlineData("MapsBroker")]          // Automatic by default: no longer starts at boot
    public void CleanupSetsManualSoTheyStillStartWhenNeeded(string service) =>
        Assert.Equal(3, ServiceControlService.CleanupTarget(service));

    [Theory]
    [InlineData("RemoteRegistry")]
    [InlineData("RemoteAccess")]
    [InlineData("NetTcpPortSharing")]
    public void ServicesWindowsShipsOffStayOff(string service) =>
        Assert.Equal(4, ServiceControlService.CleanupTarget(service));

    // ── The rules ──────────────────────────────────────────────────────────

    private static ServiceFacts F(int start, int target = 3, bool ntp = false, bool recorded = false, bool users = false) =>
        new(Start: start, Target: target, NoTelemetryProOwns: ntp, Recorded: recorded, UsersChoice: users);

    [Fact]
    public void CleanupRules_RunInThisOrder() => Assert.Equal(new[]
    {
        "No Telemetry Pro keeps it off", "Already set", "You turned it off on the Services page",
        "Turned off outside Systema", "An older Systema turned it off", "Turned on by you or an app",
        "Windows won't let it change", "Starts with Windows", "Anything else",
    }, ServiceCleanupRules.CleanupRuleNames.ToArray());

    // A service Windows won't let change kept the cleanup "to do" forever: never done, its switch
    // off, Auto Pilot retrying (audit #37, 0.7.384). Left alone while it's still as it was refused.
    [Fact]
    public void AServiceWindowsRefused_IsLeftAlone_UntilItChanges()
    {
        var refused = new ServiceFacts(Start: 2, Target: 3, NoTelemetryProOwns: false, Recorded: true, UsersChoice: false, RefusedAt: 2);
        Assert.Equal(new CleanupDecision(CleanupAction.Leave, "Windows won't let it change"), ServiceCleanupRules.DecideCleanup(refused));

        // Its start type changed since: asked again.
        var changed = refused with { Start = 2, RefusedAt = 4 };
        Assert.Equal(CleanupAction.Change, ServiceCleanupRules.DecideCleanup(changed).Action);

        // Never refused: as before.
        Assert.Equal("Starts with Windows", ServiceCleanupRules.DecideCleanup(F(2)).Rule);
    }

    [Fact]
    public void ARefusal_IsRememberedAndNamed()
    {
        string svc = ReadSrc();
        Assert.Contains("MarkRefused(name, facts.Start);", svc);
        Assert.Contains("RefusedAt:          RefusedAt(name));", svc);
        Assert.Contains("Windows wouldn't let {string.Join(\", \", refused)} change", svc);
        Assert.Contains("ServiceRefusals", Systema.Services.SettingsService.UndoDataSubkeys);
    }

    [Fact]
    public void UndoRules_RunInThisOrder() => Assert.Equal(new[]
    {
        "No Telemetry Pro keeps it off", "You turned it off on the Services page", "Not Systema's setting",
        "Already how it was", "Put back",
    }, ServiceCleanupRules.UndoRuleNames.ToArray());

    [Theory]
    //          start target ntp    recorded users  → action          rule
    [InlineData(2,    3,     false, false,   false, "Change",       "Starts with Windows")]
    [InlineData(3,    3,     false, false,   false, "Leave",        "Already set")]
    [InlineData(4,    3,     false, true,    false, "BackToManual", "An older Systema turned it off")]
    [InlineData(4,    3,     false, false,   false, "Leave",        "Turned off outside Systema")]
    [InlineData(4,    3,     false, true,    true,  "Leave",        "You turned it off on the Services page")]
    // wercplsupport is in No Telemetry Pro's list too: setting it Manual here would make that
    // feature read "off", Auto Pilot would put it back, and the two would flip it forever.
    [InlineData(4,    3,     true,  true,    false, "Leave",        "No Telemetry Pro keeps it off")]
    [InlineData(4,    4,     false, false,   false, "Leave",        "Already set")]
    // Remote Registry, Routing and Remote Access, Net.Tcp Port Sharing ship off: switched on, IT,
    // a VPN server or an app needs them.
    [InlineData(2,    4,     false, false,   false, "Leave",        "Turned on by you or an app")]
    [InlineData(3,    4,     false, true,    false, "Leave",        "Turned on by you or an app")]
    // A Start value it doesn't recognise: left alone.
    [InlineData(-1,   3,     false, false,   false, "Leave",        "Anything else")]
    [InlineData(7,    3,     false, false,   false, "Leave",        "Anything else")]
    public void Cleanup(int start, int target, bool ntp, bool recorded, bool users, string action, string rule)
    {
        var d = ServiceCleanupRules.DecideCleanup(F(start, target, ntp, recorded, users));
        Assert.Equal((action, rule), (d.Action.ToString(), d.Rule));
    }

    [Theory]
    //          start target ntp    recorded users  original → action     rule
    [InlineData(3,    3,     false, true,    false, 2,       "PutBack", "Put back")]        // the cleanup's Manual, was Automatic
    [InlineData(4,    3,     false, false,   false, 3,       "PutBack", "Put back")]        // an older version's Disabled, before records
    [InlineData(4,    3,     false, true,    true,  2,       "Leave",   "You turned it off on the Services page")]
    [InlineData(4,    3,     true,  true,    false, 2,       "Leave",   "No Telemetry Pro keeps it off")]
    [InlineData(2,    3,     false, true,    false, 2,       "Leave",   "Not Systema's setting")]   // put back to Automatic since
    [InlineData(3,    3,     false, false,   false, 3,       "Leave",   "Not Systema's setting")]   // Manual, never Systema's
    [InlineData(2,    4,     false, false,   false, 4,       "Leave",   "Not Systema's setting")]   // a VPN server's Routing and Remote Access
    [InlineData(3,    3,     false, true,    false, 3,       "Leave",   "Already how it was")]
    [InlineData(4,    4,     false, false,   false, 4,       "Leave",   "Already how it was")]
    public void Undo(int start, int target, bool ntp, bool recorded, bool users, int original, string action, string rule)
    {
        var d = ServiceCleanupRules.DecideUndo(F(start, target, ntp, recorded, users), new Lazy<int>(() => original));
        Assert.Equal((action, rule), (d.Action.ToString(), d.Rule));
    }

    // Reading the original uses its record up, so a service that isn't Systema's keeps its record.
    [Fact]
    public void Undo_OnlyReadsTheOriginalOnceTheServiceIsStillSystemas()
    {
        int reads = 0;
        var original = new Lazy<int>(() => { reads++; return 2; });
        ServiceCleanupRules.DecideUndo(F(2, recorded: true), original);               // Not Systema's setting
        ServiceCleanupRules.DecideUndo(F(4, ntp: true, recorded: true), original);    // No Telemetry Pro's
        ServiceCleanupRules.DecideUndo(F(4, recorded: true, users: true), original);  // the user's own
        Assert.Equal(0, reads);

        Assert.Equal(UndoAction.PutBack, ServiceCleanupRules.DecideUndo(F(4, recorded: true), original).Action);
        Assert.Equal(1, reads);
    }

    // One run of the cleanup leaves every possible state at one the rules call done, so Auto Pilot
    // (which re-runs it whenever it isn't) can never loop.
    [Fact]
    public void OneRunLeavesNothingToDo()
    {
        foreach (int target in new[] { 3, 4 })
        foreach (int start in new[] { -1, 0, 1, 2, 3, 4, 5 })
        foreach (bool ntp in new[] { false, true })
        foreach (bool recorded in new[] { false, true })
        foreach (bool users in new[] { false, true })
        {
            var f = F(start, target, ntp, recorded, users);
            var after = ServiceCleanupRules.DecideCleanup(f).Action switch
            {
                CleanupAction.Change       => f with { Start = f.Target, Recorded = true },
                CleanupAction.BackToManual => f with { Start = 3 },
                _                          => f,
            };
            Assert.Equal(CleanupAction.Leave, ServiceCleanupRules.DecideCleanup(after).Action);
        }
    }

    // ── The service decides through the rules ───────────────────────────────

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

    private static readonly string Src = ReadSrc();

    private static string ReadSrc()
    {
        string dir = AppContext.BaseDirectory;
        while (!Directory.Exists(Path.Combine(dir, "src", "Systema"))) dir = Directory.GetParent(dir)!.FullName;
        return File.ReadAllText(Path.Combine(dir, "src", "Systema", "Services", "ServiceControlService.cs")).Replace("\r\n", "\n");
    }

    private static string Clean   => Body(Src, "public async Task<TweakResult> DisableRecommendedServicesAsync(bool gamesInstalled)");
    private static string Remain  => Body(Src, "public List<string> GetRemainingRecommendedServices(bool gamesInstalled)");
    private static string Restore => Body(Src, "public async Task<TweakResult> RestoreRecommendedServicesAsync(bool gamesInstalled)");

    [Fact]
    public void TheCleanupItsDoneCheckAndItsUndoAllAskTheRules()
    {
        Assert.Contains("ServiceCleanupRules.DecideCleanup(", Clean);
        Assert.Contains("ServiceCleanupRules.DecideCleanup(", Remain);   // done = nothing left to change
        Assert.Contains("ServiceCleanupRules.DecideUndo(", Restore);

        // None decides anything itself: no start types compared, no records or choices read.
        foreach (var body in new[] { Clean, Remain, Restore })
        {
            Assert.DoesNotMatch(@"\b(cur|start|currentStart)\s*(==|!=|<=|>=|<|>)\s*\d", body);
            Assert.DoesNotContain("HasCapturedDefault(", body);
            Assert.DoesNotContain("IsUserChoice(", body);
        }
    }

    [Fact]
    public void CleanupWritesTheTargetNotABlanketDisabled()
    {
        Assert.Contains("SetServiceStart(name, facts.Target)", Clean);
        Assert.DoesNotContain("SetValue(\"Start\", 4", Clean);
        Assert.DoesNotContain("\"disabled\"", Clean);
    }

    [Fact]
    public void AServiceInUseIsNeverStopped()
    {
        // Only a service just moved off "start with Windows" is stopped. A Manual service that's
        // running is in use (a hotspot, a scan, the touch keyboard), and Auto Pilot runs this again.
        string clean = Clean;
        int change = clean.IndexOf("case CleanupAction.Change:", StringComparison.Ordinal);
        int set    = clean.IndexOf("SetServiceStart(name, facts.Target)", StringComparison.Ordinal);
        int stop   = clean.IndexOf("StopIfRunning(name)", StringComparison.Ordinal);
        int back   = clean.IndexOf("case CleanupAction.BackToManual:", StringComparison.Ordinal);
        Assert.True(change > 0 && change < set && set < stop && stop < back,
            "StopIfRunning belongs to the Change case, after the start type has been set");
        Assert.Equal(1, clean.Split("StopIfRunning(").Length - 1);
    }

    [Fact]
    public void NoTelemetryProsServicesAreKnownByNameCheaply()
    {
        // The done check runs on the Services page's UI thread, so it mustn't list every service.
        string keeps = Body(Src, "private static Func<string, bool> NoTelemetryProKeepsOff()");
        Assert.Contains("NoTelemetryProEnabled", keeps);
        Assert.Contains("TelemetryServices.Contains(", keeps);
        Assert.Contains("ExtraTelemetryServices.Contains(", keeps);
        Assert.Contains("UsageReportServicePrefix", keeps);
        Assert.DoesNotContain("GetServices(", keeps);
        Assert.DoesNotContain("EffectiveExtraTelemetryServices()", keeps);
        foreach (var body in new[] { Clean, Remain, Restore })
            Assert.Contains("NoTelemetryProKeepsOff()", body);
    }
}
