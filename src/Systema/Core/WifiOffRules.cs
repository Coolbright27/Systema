// ════════════════════════════════════════════════════════════════════════════
// WifiOffRules.cs  ·  Game Boost's "Turn off Wi-Fi when you're on a cable", as ordered rules
// ════════════════════════════════════════════════════════════════════════════
//
// The switch counted any adapter that wasn't named "Virtual", "VPN" or "TAP" as a cable.
// Cloudflare WARP, WireGuard and Tailscale adapters aren't named that way, so with one of them
// connected over Wi-Fi, starting a game turned Wi-Fi off and the internet with it. A dock, or a
// cable to another PC that has no internet, did the same (audit #52).
//
// Now a cable means a real wired adapter (the same hardware check DNS uses: the driver says
// physical, the device is plugged in, nothing in its name says VPN), and Wi-Fi only goes off
// when Windows says that cable has internet. FIRST MATCH WINS, and the rule's name is the
// reason. Pure, so every rule is unit-tested (WifiOffRulesTests).
//
// RELATED FILES
//   Services/GameBoosterService.cs   — gathers the facts at boost start, turns Wi-Fi off and back on
//   Services/DnsService.cs           — GetPhysicalAdapters, the real-hardware check
// ════════════════════════════════════════════════════════════════════════════

namespace Systema.Core;

/// <summary>What the wired connection has, from Windows' own connectivity check.</summary>
internal enum CableInternet
{
    /// <summary>No real wired adapter is connected.</summary>
    NoCable,
    /// <summary>A cable is connected, but Windows says it has no internet (or only a login page).</summary>
    NoInternet,
    /// <summary>A cable is connected, but Windows can't say whether it has internet.</summary>
    Unknown,
    /// <summary>A cable is connected and Windows says it has internet.</summary>
    Internet,
}

internal readonly record struct WifiOffFacts(
    /// <summary>Wi-Fi's radio: on, off, or null when it can't be read.</summary>
    bool? WifiOn,
    /// <summary>The wired connection. Lazy: only read when the rules get that far.</summary>
    Lazy<CableInternet> Cable);

internal enum WifiOffAction { LeaveWifi, TurnWifiOff }

internal readonly record struct WifiOffDecision(WifiOffAction Action, string Rule);

internal static class WifiOffRules
{
    // Windows' NL_NETWORK_CONNECTIVITY_LEVEL_HINT values (netioapi.h).
    internal const int LevelUnknown = 0, LevelNone = 1, LevelLocalAccess = 2,
                       LevelInternet = 3, LevelConstrainedInternet = 4, LevelHidden = 5;

    private sealed record Rule(string Name, Func<WifiOffFacts, bool> Applies, WifiOffAction Action);

    /// <summary>
    /// FIRST MATCH WINS:
    ///   1. Wi-Fi is already off                  → leave it (the restore would turn it ON)
    ///   2. No cable connected                    → leave Wi-Fi on
    ///   3. The cable has no internet             → leave Wi-Fi on
    ///   4. Can't tell if the cable has internet  → leave Wi-Fi on
    ///   5. On a cable with internet              → turn Wi-Fi off
    /// </summary>
    private static readonly Rule[] Rules =
    {
        new("Wi-Fi is already off",                 f => f.WifiOn == false,                          WifiOffAction.LeaveWifi),
        new("No cable connected",                   f => f.Cable.Value == CableInternet.NoCable,     WifiOffAction.LeaveWifi),
        new("The cable has no internet",            f => f.Cable.Value == CableInternet.NoInternet,  WifiOffAction.LeaveWifi),
        new("Can't tell if the cable has internet", f => f.Cable.Value == CableInternet.Unknown,     WifiOffAction.LeaveWifi),
        new("On a cable with internet",             _ => true,                                       WifiOffAction.TurnWifiOff),
    };

    /// <summary>The rule names, in order (pinned by WifiOffRulesTests).</summary>
    public static IEnumerable<string> RuleNames => Rules.Select(r => r.Name);

    public static WifiOffDecision Decide(WifiOffFacts f)
    {
        foreach (var rule in Rules)
            if (rule.Applies(f)) return new(rule.Action, rule.Name);
        return new(WifiOffAction.LeaveWifi, "");   // unreachable: the last rule always applies
    }

    /// <summary>
    /// The wired connection, from Windows' connectivity level for each connected real wired
    /// adapter (null when Windows couldn't be asked). One with internet is enough. A login page
    /// (constrained) isn't internet. Anything Windows won't say counts as unknown.
    /// </summary>
    public static CableInternet CableFrom(IEnumerable<int?> levelsOfConnectedCables)
    {
        bool any = false, unknown = false;
        foreach (var level in levelsOfConnectedCables)
        {
            any = true;
            if (level == LevelInternet) return CableInternet.Internet;
            if (level is null or LevelUnknown or LevelHidden) unknown = true;
        }
        return !any ? CableInternet.NoCable : unknown ? CableInternet.Unknown : CableInternet.NoInternet;
    }
}
