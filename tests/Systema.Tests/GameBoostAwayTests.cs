// GameBoostAwayTests.cs
//
// Two Game Boost edges left over from the exit fix (0.7.372):
//
//  1. Wi-Fi the user had OFF came back ON after a boost. "Turn off Wi-Fi when on a cable" switched
//     off a radio that was already off, recorded that it had, and the restore turned it on.
//  2. A boost holds Dell charging at 50-55%, and closing the lid mid-game doesn't end the session,
//     so a laptop left asleep on the charger didn't charge. Charging is now handed back when the
//     screen turns off (the first step of Modern Standby) or the PC sleeps, and paused again once
//     the user is back with the boost still running.
//
// The radio-state parse runs on real byte layouts; the rest is pinned against the source, since
// it needs the real BIOS and power notifications.

using System;
using System.IO;
using Systema.Services;
using Xunit;

namespace Systema.Tests;

public class GameBoostAwayTests
{
    // ── Wi-Fi: never "restore" a radio that was off ────────────────────────

    /// <summary>A WLAN_RADIO_STATE: band count, then (index, software, hardware) per band; 1 = on, 2 = off.</summary>
    private static byte[] RadioState(params (int Software, int Hardware)[] bands)
    {
        var bytes = new byte[4 + 64 * 12];   // what WlanQueryInterface hands back: 772 bytes
        BitConverter.GetBytes(bands.Length).CopyTo(bytes, 0);
        for (int b = 0; b < bands.Length; b++)
        {
            int at = 4 + b * 12;
            BitConverter.GetBytes(b).CopyTo(bytes, at);
            BitConverter.GetBytes(bands[b].Software).CopyTo(bytes, at + 4);
            BitConverter.GetBytes(bands[b].Hardware).CopyTo(bytes, at + 8);
        }
        return bytes;
    }

    [Fact]
    public void WifiIsOnWhenAnyBandIsOnInSoftwareAndHardware()
    {
        // The dev laptop's AX201: six bands, all on.
        Assert.True(GameBoosterService.AnyWifiBandOn(RadioState((1, 1), (1, 1), (1, 1), (1, 1), (1, 1), (1, 1))));
        Assert.True(GameBoosterService.AnyWifiBandOn(RadioState((2, 1), (1, 1))));
    }

    [Fact]
    public void WifiIsOffWhenTheUserOrTheSwitchTurnedItOff()
    {
        Assert.False(GameBoosterService.AnyWifiBandOn(RadioState((2, 1), (2, 1))));   // Quick Settings off
        Assert.False(GameBoosterService.AnyWifiBandOn(RadioState((1, 2))));           // hardware switch off
        Assert.False(GameBoosterService.AnyWifiBandOn(RadioState()));                 // no bands
    }

    [Fact]
    public void ATruncatedRadioStateIsReadSafely()
    {
        Assert.False(GameBoosterService.AnyWifiBandOn(Array.Empty<byte>()));
        var claimsMore = RadioState((1, 1));
        BitConverter.GetBytes(500).CopyTo(claimsMore, 0);                  // count larger than the data
        Assert.True(GameBoosterService.AnyWifiBandOn(claimsMore));
        Assert.False(GameBoosterService.AnyWifiBandOn(new byte[] { 1, 0, 0, 0, 0, 0 }));   // count 1, no entry
    }

    private static string Read(params string[] parts)
    {
        string dir = AppContext.BaseDirectory;
        for (int i = 0; i < 8 && dir != null; i++)
        {
            string p = Path.Combine(dir, Path.Combine(parts));
            if (File.Exists(p)) return File.ReadAllText(p);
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

    private static readonly string Booster = Read("src", "Systema", "Services", "GameBoosterService.cs");

    [Fact]
    public void WifiAlreadyOffIsLeftAloneBeforeAnythingIsRecorded()
    {
        // 0.7.379: the check is the first rule of Core/WifiOffRules.cs ("Wi-Fi is already off"),
        // decided before anything is recorded.
        string wifi = Body(Booster, "private void ApplyDisableWifi()");
        Assert.True(At(wifi, "WifiOn: IsWifiRadioOn()") < At(wifi, "_wifiRadioDisabled = true;"));
        Assert.True(At(wifi, "if (decision.Action != WifiOffAction.TurnWifiOff)") < At(wifi, "_wifiRadioDisabled = true;"));
        Assert.Equal("Wi-Fi is already off", Systema.Core.WifiOffRules.RuleNames.First());
    }

    // ── Away from the PC: let the battery charge ───────────────────────────

    [Fact]
    public void OnlyAScreenThatIsOffCountsAsAway()
    {
        Assert.True(GameBoosterService.IsDisplayOff(0));
        Assert.False(GameBoosterService.IsDisplayOff(1));   // on
        Assert.False(GameBoosterService.IsDisplayOff(2));   // dimmed
    }

    [Fact]
    public void TheWatchStartsAfterCrashRecoveryAndStopsOnTheWayOut()
    {
        string start = Body(Booster, "public void StartMonitoring(TrayService tray)");
        Assert.True(At(start, "RecoverBoostStateFromCrash();") < At(start, "StartAwayWatch();"));

        string end = Body(Booster, "public bool EndBoostForExit(string reason, TimeSpan budget)");
        Assert.Contains("StopAwayWatch();", end);
    }

    [Fact]
    public void TheCallbackStaysAliveAndSleepIsWatchedToo()
    {
        string watch = Body(Booster, "private void StartAwayWatch()");
        Assert.Contains("_displayCallback     = OnPowerSettingChanged;", watch);   // a field, so the GC can't collect it
        Assert.Contains("PowerSettingRegisterNotification(", watch);
        Assert.Contains("SystemEvents.PowerModeChanged += OnPowerModeChangedForAway;", watch);
    }

    [Fact]
    public void AwayActsAtOnceAndBackWaitsForTheScreenToStayOn()
    {
        string changed = Body(Booster, "private void OnAwayChanged(bool away, string what)");
        int delay = At(changed, "await Task.Delay(BackSettleDelay);");
        Assert.True(At(changed, "if (!away)") < delay);                                  // only coming back waits
        Assert.True(delay < At(changed, "if (gen != Volatile.Read(ref _awayGeneration)) return;"));
        Assert.True(At(changed, "lock (_lock)") > delay);                                // and changes happen under the boost lock
    }

    [Fact]
    public void ChargingIsHandedBackOnlyDuringABoostAndTheSnapshotIsKept()
    {
        string resume = Body(Booster, "private void ResumeChargingWhileAway(string what)");
        Assert.Contains("if (!_boostActive || _chargingResumedForAway || _batteryPauseSnapshot == null) return;", resume);
        Assert.Contains("_batteryPause.Resume(_batteryPauseSnapshot);", resume);
        Assert.DoesNotContain("_batteryPauseSnapshot = null", resume);   // the boost's own restore still needs it

        string again = Body(Booster, "private void PauseChargingAgainAfterAway()");
        Assert.True(At(again, "if (!_boostActive || !_settings.GameBoosterPauseCharging) return;") < At(again, "ApplyBatteryPause();"));
        Assert.True(At(again, "ApplyBatteryPause();") < At(again, "PersistBoostState();"));

        // Pausing again must not replace the pre-boost mode with whatever the BIOS reads now: if
        // handing charging back had failed, that read is the boost's own cap, and the boost's
        // restore would keep charging capped for good.
        Assert.True(At(again, "var original = _batteryPauseSnapshot;") < At(again, "ApplyBatteryPause();"));
        Assert.True(At(again, "ApplyBatteryPause();") < At(again, "if (original != null) _batteryPauseSnapshot = original;"));
        Assert.True(At(again, "if (original != null) _batteryPauseSnapshot = original;") < At(again, "PersistBoostState();"));
    }

    [Fact]
    public void TheBoostsOwnRestoreClearsTheAwayFlag()
    {
        string restore = Body(Booster, "private void RestoreBoostOptions()");
        Assert.True(At(restore, "_chargingResumedForAway = false;") < At(restore, "RestoreBatteryPause();"));

        string pre = Body(Booster, "private void ReadBoostOriginals()");
        Assert.Contains("_chargingResumedForAway = false;", pre);   // a new boost starts clean
    }
}
