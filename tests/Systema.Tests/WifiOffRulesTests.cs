// WifiOffRulesTests.cs
//
// #52  "Turn off Wi-Fi when you're on a cable" counted any adapter not named "Virtual", "VPN" or
//      "TAP" as a cable, so a Cloudflare WARP, WireGuard or Tailscale tunnel over Wi-Fi made a game
//      start turn Wi-Fi off and the internet with it. A dock or a cable with no internet did the
//      same. Now Wi-Fi only goes off on a real wired adapter Windows says has internet
//      (Core/WifiOffRules.cs).

using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Systema.Core;
using Systema.Services;
using Xunit;
using Xunit.Abstractions;

namespace Systema.Tests;

public class WifiOffRulesTests
{
    private readonly ITestOutputHelper _out;
    public WifiOffRulesTests(ITestOutputHelper output) => _out = output;

    [Fact]
    public void Rules_RunInThisOrder() => Assert.Equal(new[]
    {
        "Wi-Fi is already off", "No cable connected", "The cable has no internet",
        "Can't tell if the cable has internet", "On a cable with internet",
    }, WifiOffRules.RuleNames.ToArray());

    [Theory]
    //          Wi-Fi on    cable          → action          rule
    [InlineData(false,      "Internet",    "LeaveWifi",      "Wi-Fi is already off")]
    [InlineData(true,       "NoCable",     "LeaveWifi",      "No cable connected")]       // a WARP / WireGuard tunnel is no cable
    [InlineData(true,       "NoInternet",  "LeaveWifi",      "The cable has no internet")] // a dock, a cable to another PC
    [InlineData(true,       "Unknown",     "LeaveWifi",      "Can't tell if the cable has internet")]
    [InlineData(true,       "Internet",    "TurnWifiOff",    "On a cable with internet")]
    [InlineData(null,       "Internet",    "TurnWifiOff",    "On a cable with internet")]  // radio unreadable: as before
    [InlineData(null,       "NoCable",     "LeaveWifi",      "No cable connected")]
    public void Decide(bool? wifiOn, string cable, string action, string rule)
    {
        var d = WifiOffRules.Decide(new WifiOffFacts(wifiOn, new Lazy<CableInternet>(() => Enum.Parse<CableInternet>(cable))));
        Assert.Equal((action, rule), (d.Action.ToString(), d.Rule));
    }

    [Fact]
    public void WithWifiAlreadyOffTheCableIsntEvenRead()
    {
        var cable = new Lazy<CableInternet>(() => CableInternet.Internet);
        WifiOffRules.Decide(new WifiOffFacts(false, cable));
        Assert.False(cable.IsValueCreated);
    }

    [Theory]
    [InlineData(new int[0],      "NoCable")]
    [InlineData(new[] { 3 },     "Internet")]
    [InlineData(new[] { 1 },     "NoInternet")]
    [InlineData(new[] { 2 },     "NoInternet")]   // local network only
    [InlineData(new[] { 4 },     "NoInternet")]   // a login page (constrained) isn't internet
    [InlineData(new[] { 0 },     "Unknown")]
    [InlineData(new[] { 5 },     "Unknown")]      // hidden
    [InlineData(new[] { 1, 3 },  "Internet")]     // one cable with internet is enough
    [InlineData(new[] { 1, -1 }, "Unknown")]      // -1 here = Windows couldn't be asked
    public void TheCableFromWindowsOwnCheck(int[] levels, string cable) =>
        Assert.Equal(cable, WifiOffRules.CableFrom(levels.Select(l => l < 0 ? (int?)null : l)).ToString());

    [Fact]
    public void TheConnectivityStructMatchesWindows() =>
        Assert.Equal(12, Marshal.SizeOf<GameBoosterService.NL_NETWORK_CONNECTIVITY_HINT>());

    // ── Pinned in the source ────────────────────────────────────────────────

    private static string Read(params string[] parts)
    {
        string dir = AppContext.BaseDirectory;
        while (!Directory.Exists(Path.Combine(dir, "src", "Systema"))) dir = Directory.GetParent(dir)!.FullName;
        return File.ReadAllText(Path.Combine(new[] { dir, "src", "Systema" }.Concat(parts).ToArray())).Replace("\r\n", "\n");
    }

    [Fact]
    public void TheBoostAsksTheRulesWithRealWiredAdapters()
    {
        string booster = Read("Services", "GameBoosterService.cs");
        Assert.Contains("var decision = WifiOffRules.Decide(new WifiOffFacts(", booster);
        Assert.Contains("Cable:  new Lazy<CableInternet>(ReadCableInternet)", booster);
        Assert.Contains("DnsService.GetPhysicalAdapters()", booster);
        Assert.Contains(".Where(a => a.IfType == 6)", booster);
        Assert.DoesNotContain("n.Description.Contains(\"VPN\"", booster);   // the old name-only check
    }

    // Reads only: what this PC's wired connection looks like to the rules right now.
    [Fact]
    public void ThisPcsCableReadsWithoutChangingAnything()
    {
        var cable = GameBoosterService.ReadCableInternet();
        _out.WriteLine($"Wired connection: {cable}");
        Assert.True(Enum.IsDefined(cable));
    }
}
