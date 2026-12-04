// AutoPilotKeeperTests.cs
//
// #4  After a silent start (every boot, every update) nothing stopped the page refresh, because the
//     window that normally stops it never opened: Home refreshed every second in the tray, forever.
// #5  Auto Pilot Mode's "puts them back if anything changes them" lived only in that refresh, so it
//     stopped for good once the window had been opened and closed. And ONE drifted item re-ran the
//     whole pass (DISM, gpupdate, a Windows Update scan...), so items that could never read done
//     looped all of it every 30 s: SMBv1 until a restart, DNS with a VPN up, a protected service.
//
// Now: tray-only from a silent start; a 5-minute keeper that runs whatever the window is doing;
// only the drifted items are put back, with a back-off; and the DNS and SMBv1 checks mean what
// their applies do.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Systema.Services;
using Systema.ViewModels;
using Xunit;

namespace Systema.Tests;

public class AutoPilotKeeperTests
{
    // ── Putting back only what drifted, with a back-off ────────────────────

    private static readonly DateTime T0 = new(2026, 11, 27, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void ADriftedItemIsPutBackAtOnceTheFirstTime()
    {
        var state = new Dictionary<string, (int, DateTime)>();
        var due = DashboardViewModel.DueForHeal(new[] { ("DNS", false), ("Game Boost", true) }, state, T0);
        Assert.Equal(new[] { "DNS" }, due);
        Assert.Equal((1, T0), state["DNS"]);
    }

    [Fact]
    public void AnItemThatWontStayPutBacksOffInsteadOfLooping()
    {
        var state = new Dictionary<string, (int, DateTime)>();
        var items = new[] { ("SMBv1 removed", false) };

        Assert.Single(DashboardViewModel.DueForHeal(items, state, T0));                       // try 1
        Assert.Empty(DashboardViewModel.DueForHeal(items, state, T0.AddMinutes(5)));          // keeper tick: waits
        Assert.Empty(DashboardViewModel.DueForHeal(items, state, T0.AddMinutes(29)));
        Assert.Single(DashboardViewModel.DueForHeal(items, state, T0.AddMinutes(30)));        // try 2
        Assert.Empty(DashboardViewModel.DueForHeal(items, state, T0.AddMinutes(30 + 119)));
        Assert.Single(DashboardViewModel.DueForHeal(items, state, T0.AddMinutes(30 + 120)));  // try 3
        Assert.Empty(DashboardViewModel.DueForHeal(items, state, T0.AddMinutes(150 + 479)));
        Assert.Single(DashboardViewModel.DueForHeal(items, state, T0.AddMinutes(150 + 480))); // try 4, then every 8 h
        Assert.Equal(4, state["SMBv1 removed"].Item1);
    }

    [Fact]
    public void AnItemThatReadsDoneAgainIsForgotten()
    {
        var state = new Dictionary<string, (int, DateTime)>();
        DashboardViewModel.DueForHeal(new[] { ("DNS", false) }, state, T0);
        DashboardViewModel.DueForHeal(new[] { ("DNS", true) }, state, T0.AddMinutes(5));
        Assert.False(state.ContainsKey("DNS"));

        // Drifting again later is treated as new: put back at once.
        Assert.Single(DashboardViewModel.DueForHeal(new[] { ("DNS", false) }, state, T0.AddMinutes(10)));
    }

    [Fact]
    public void TheRetryDelaysAreHalfAnHourTwoHoursThenEight()
    {
        Assert.Equal(TimeSpan.Zero,             DashboardViewModel.HealRetryDelay(0));
        Assert.Equal(TimeSpan.FromMinutes(30),  DashboardViewModel.HealRetryDelay(1));
        Assert.Equal(TimeSpan.FromHours(2),     DashboardViewModel.HealRetryDelay(2));
        Assert.Equal(TimeSpan.FromHours(8),     DashboardViewModel.HealRetryDelay(3));
        Assert.Equal(TimeSpan.FromHours(8),     DashboardViewModel.HealRetryDelay(40));
    }

    // ── The DNS and SMBv1 checks mean what their applies do ────────────────

    [Fact]
    public void DnsCountsAsSetOnlyWhenThePrimaryServerIsFirst()
    {
        Assert.True (DnsService.PrimaryIs("1.1.1.1,1.0.0.1", "1.1.1.1"));
        Assert.True (DnsService.PrimaryIs("1.1.1.1 1.0.0.1", "1.1.1.1"));
        Assert.True (DnsService.PrimaryIs("1.1.1.1", "1.1.1.1"));
        Assert.False(DnsService.PrimaryIs("1.0.0.1,1.1.1.1", "1.1.1.1"));
        Assert.False(DnsService.PrimaryIs("", "1.1.1.1"));
        Assert.False(DnsService.PrimaryIs(null, "1.1.1.1"));
    }

    [Fact]
    public void AnSmbV1RemovalCountsOnlyUntilTheNextRestart()
    {
        long boot = OptionalFeaturesService.CurrentBootTicks();
        Assert.True (OptionalFeaturesService.SameBoot(boot, boot));
        Assert.True (OptionalFeaturesService.SameBoot(boot, boot + TimeSpan.TicksPerSecond * 30));   // clock drift
        Assert.False(OptionalFeaturesService.SameBoot(boot, boot + TimeSpan.TicksPerMinute * 5));    // a later boot
        Assert.False(OptionalFeaturesService.SameBoot(0, boot));                                     // never removed
    }

    // ── Pinned in the source ───────────────────────────────────────────────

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

    private static int At(string text, string what)
    {
        int i = text.IndexOf(what, StringComparison.Ordinal);
        Assert.True(i >= 0, $"'{what}' not found");
        return i;
    }

    private static readonly string Dash = Read("src", "Systema", "ViewModels", "DashboardViewModel.cs");
    private static readonly string App  = Read("src", "Systema", "App.xaml.cs");

    [Fact]
    public void ASilentStartIsTrayOnlyAndShowingTheWindowRestartsTheRefresh()
    {
        int silent = At(App, "if (silent)");
        string branch = App[silent..(silent + 900)];
        Assert.True(At(branch, "_trayService.EnterGhostMode();") < At(branch, "_mainVm.SetTrayOnly(true);"));

        string show = Body(App, "private void ShowMainWindow()");
        Assert.True(At(show, "_mainVm.SetTrayOnly(false);") < At(show, "_mainWindow.Show();"));
    }

    [Fact]
    public void TheKeeperRunsOnItsOwnScheduleOnlyInAutoPilotMode()
    {
        Assert.Contains("KeeperInterval = TimeSpan.FromMinutes(5)", Dash);
        int timer = At(Dash, "_keeperTimer.Tick +=");
        string tick = Dash[timer..(timer + 300)];
        Assert.Contains("if (_settings.AutoPilotModeEnabled) _ = CheckAndHealAsync(withExtras: false);", tick);
        Assert.Contains("_keeperTimer.Start();", Dash);
    }

    [Fact]
    public void HomeStillChecksEveryHalfMinuteWhileItIsOnScreen()
    {
        string refresh = Body(Dash, "public Task RefreshAsync()");
        Assert.Contains("_ = CheckAndHealAsync(withExtras: true);", refresh);
    }

    [Fact]
    public void DriftIsPutBackItemByItemNeverWithAFullPass()
    {
        string check = Body(Dash, "private async Task<AutoPilotCheck?> CheckAutoPilotStatusAsync(bool withExtras)");
        Assert.DoesNotContain("RunAutoPilotAsync()", check);

        string heal = Body(Dash, "private async Task CheckAndHealAsync(bool withExtras)");
        Assert.Contains("HealDriftedItemsAsync(items)", heal);
        Assert.DoesNotContain("RunAutoPilotAsync", heal);
        Assert.Contains("Interlocked.CompareExchange(ref _autoPilotCheckInFlight, 1, 0) != 0) return;", heal);

        string items = Body(Dash, "private async Task<bool> HealDriftedItemsAsync(IReadOnlyList<AutoPilotItem> items)");
        Assert.Contains("DueForHeal(", items);
        Assert.Contains("await meta.Apply();", items);
    }

    [Fact]
    public void ABackgroundCheckKeepsTheSuggestionsItDidNotRead()
    {
        string check = Body(Dash, "private async Task<AutoPilotCheck?> CheckAutoPilotStatusAsync(bool withExtras)");
        Assert.Contains("if (withExtras) await RunOnLargeStackAsync(() =>", check);
        int keep = At(check, "if (withExtras)\n");
        Assert.True(keep < At(check, "_extraRecs.Clear();"));
    }

    [Fact]
    public void TheDnsItemUsesTheSameAdaptersAsItsApply()
    {
        Assert.Contains("var dnsCheck = _dnsService.CheckForAutoPilot(cf);", Dash);
        Assert.Contains("Detail = dnsCheck.Detail,", Dash);
        Assert.DoesNotContain("dns.Contains(\"1.1.1.1\")", Dash);
    }

    [Fact]
    public void SmbV1IsNeverRemovedTwiceInOneBoot()
    {
        // 0.7.378 (#33): Auto Pilot never removes SMBv1 at all, and the one suggestion that can asks
        // Core/SmbV1Rules.cs first, whose "Removed, finishes after a restart" rule stops a second DISM.
        Assert.Single(Dash.Split("RemoveSMBv1Async(").Skip(1));
        Assert.Contains("if (SmbV1Rules.Decide(SmbV1Now()).SuggestRemoving) await _optFeatures.RemoveSMBv1Async();", Dash);
        Assert.Contains("RemovalWaitsForRestart: _optFeatures.IsSMBv1RemovalPendingRestart()", Dash);
    }
}
