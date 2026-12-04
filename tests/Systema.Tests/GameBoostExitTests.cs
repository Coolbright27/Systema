// GameBoostExitTests.cs
//
// Quitting Systema, or Windows signing out, restarting or shutting down, used to leave an active
// Game Boost running: GameBoosterService.Dispose was the only thing that ended a boost on the way
// out, and nothing ever called it. Everything the boost changed outlived Systema until it next
// started: Dell charging held at 50-55% (the BIOS keeps it, so a laptop shut down mid-game didn't
// charge overnight), Bluetooth disabled in Device Manager, Wi-Fi off, notifications silenced.
// The dev laptop's own log shows it (2026-11-27): a Fortnite boost paused charging at 20:48 and
// was only undone when Systema next started at 21:22.
//
// A second gap: Wi-Fi and Bluetooth were switched off on fire-and-forget workers AFTER the
// crash-recovery file was written, so a crash or power loss left them off for good, and a boost
// that ended within seconds restored before they had switched off.
//
// These pin the fix against the source. Ending a real boost needs real hardware (the Dell BIOS,
// the radios), so it can't run in a test.

using System;
using System.IO;
using Xunit;

namespace Systema.Tests;

public class GameBoostExitTests
{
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

    /// <summary>The text between the braces that follow <paramref name="signature"/>.</summary>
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

    private static readonly string App     = Read("src", "Systema", "App.xaml.cs");
    private static readonly string Booster = Read("src", "Systema", "Services", "GameBoosterService.cs");

    // ── Every way out ends the boost ───────────────────────────────────────

    [Fact]
    public void TrayExitEndsTheBoostBeforeTearingDown()
    {
        string exit = Body(App, "private void ExplicitShutdown()");
        Assert.True(At(exit, "EndBoostBeforeExit(") < At(exit, "CrashGuard.Stop();"));
        Assert.True(At(exit, "EndBoostBeforeExit(") < At(exit, "Shutdown(0);"));
    }

    [Fact]
    public void SignOutRestartAndShutdownEndTheBoostFirst()
    {
        string ending = Body(App, "protected override void OnSessionEnding(SessionEndingCancelEventArgs e)");
        Assert.True(At(ending, "EndBoostBeforeExit(") < At(ending, "CrashGuard.Stop();"));
        Assert.True(At(ending, "EndBoostBeforeExit(") < At(ending, "base.OnSessionEnding(e);"));
    }

    [Fact]
    public void ProcessExitAndAFatalCrashAreCoveredToo()
    {
        int handler = At(App, "AppDomain.CurrentDomain.ProcessExit +=");
        Assert.Contains("EndBoostBeforeExit(", App[handler..(handler + 400)]);

        string crash = Body(App, "private void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)");
        Assert.Contains("EndBoostBeforeExit(", crash);
    }

    [Fact]
    public void TheAppKeepsTheBoosterAndEndsItOnlyOnce()
    {
        Assert.Contains("_gameBooster            = gameboosterService;", App);
        string helper = Body(App, "private void EndBoostBeforeExit(string reason, TimeSpan budget)");
        Assert.Contains("Interlocked.Exchange(ref _boostEndedForExit, 1) != 0) return;", helper);
        Assert.Contains("_gameBooster?.EndBoostForExit(reason, budget);", helper);
    }

    // ── Ending it on the way out is bounded and can't deadlock ─────────────

    [Fact]
    public void NoNewBoostCanStartOnceSystemaIsLeaving()
    {
        string end = Body(Booster, "public bool EndBoostForExit(string reason, TimeSpan budget)");
        Assert.True(At(end, "_exiting = true;") < At(end, "DeactivateBoost()"));

        string activate = Body(Booster, "private Action? ActivateBoost(GameMatch match)");
        Assert.True(At(activate, "if (_exiting) return null;") < At(activate, "_boostActive   = true;"));
    }

    [Fact]
    public void TheExitRestoreIsBoundedByItsBudget()
    {
        string end = Body(Booster, "public bool EndBoostForExit(string reason, TimeSpan budget)");
        Assert.Contains("Monitor.TryEnter(_lock, budget)", end);   // a boost mid-apply can't hold us forever
        Assert.Contains("work.Wait(budget)", end);                 // nor can a stuck restore
        Assert.Contains("Task.Run(", end);
    }

    [Fact]
    public void TheRestoreNeverWaitsOnTheUiThreadWhileExiting()
    {
        // EndBoostForExit restores on a worker while the UI thread waits for it, so a synchronous
        // Dispatcher.Invoke on the restore path would deadlock until the budget ran out.
        string sleep = Body(Booster, "private void RestorePreventSleep()");
        Assert.True(At(sleep, "else if (!_exiting)") < At(sleep, "Dispatcher.Invoke("));

        // The old-build WSearch restore doesn't sit in an 8 s wait on the way out either.
        string restore = Body(Booster, "private void RestoreBoostOptions()");
        Assert.True(At(restore, "if (!_exiting)") < At(restore, "svc.WaitForStatus("));
    }

    [Fact]
    public void ChargingComesBackFirstThenTheRadios()
    {
        // Windows gives an app a second or two at shutdown; the BIOS charge setting is the one
        // that outlives a power-off, so it goes first, then the radios.
        string restore = Body(Booster, "private void RestoreBoostOptions()");
        int battery = At(restore, "RestoreBatteryPause();");
        Assert.True(battery < At(restore, "RestoreBluetooth();"));
        Assert.True(At(restore, "RestoreBluetooth();") < At(restore, "RestoreWifi();"));
        Assert.True(battery < At(restore, "powercfg"));
    }

    // ── The crash-recovery file knows about everything that was changed ────

    [Fact]
    public void TheRadiosAreSwitchedInOrderNotOnFireAndForgetWorkers()
    {
        string apply = Body(Booster, "private void ApplyBoostOptions(string gameName)");
        Assert.DoesNotContain("Task.Run(ApplyDisableWifi)", apply);
        Assert.DoesNotContain("Task.Run(ApplyDisableBluetooth)", apply);
        Assert.Contains("ApplyDisableWifi();", apply);
        Assert.Contains("ApplyDisableBluetooth();", apply);
    }

    [Fact]
    public void EachRadioIsWrittenDownBeforeItGoesOff()
    {
        string wifi = Body(Booster, "private void ApplyDisableWifi()");
        int wifiMark = At(wifi, "_wifiRadioDisabled = true;");
        Assert.True(wifiMark < At(wifi, "PersistBoostState();"));
        Assert.True(At(wifi, "PersistBoostState();") < At(wifi, "SetWifiSoftwareRadio(Dot11RadioState.Off)"));

        string bt = Body(Booster, "private void ApplyDisableBluetooth()");
        int btMark = At(bt, "_bluetoothRadioDisabled = true;");
        Assert.True(btMark < At(bt, "PersistBoostState();"));
        Assert.True(At(bt, "PersistBoostState();") < At(bt, "SetBluetoothRadioEnabled(false)"));
    }

    [Fact]
    public void TheFileIsSavedAgainOnceEverythingIsApplied()
    {
        // The first save runs before any change; this one holds what applying learned (the Dell
        // charge mode read by the pause, every value the Nagle and NIC steps changed).
        string apply = Body(Booster, "private void ApplyBoostOptions(string gameName)");
        string tail = apply[^300..];
        Assert.Contains("PersistBoostState();", tail);
    }

    [Fact]
    public void TheNaglePreReadIncludesEveryValueTheApplyWrites()
    {
        string pre = Body(Booster, "private void ReadBoostOriginals()");
        Assert.Contains("restore.Add((path, \"TcpAckFrequency\", savedAck));", pre);
        Assert.Contains("restore.Add((path, \"TCPNoDelay\",      savedDelay));", pre);
        Assert.Contains("restore.Add((path, \"TcpDelAckTicks\",  savedTicks));", pre);
    }

    [Fact]
    public void AFailedChargePauseKeepsTheSnapshotThatPutsItBack()
    {
        string pause = Body(Booster, "private void ApplyBatteryPause()");
        Assert.Contains("if (paused != null) _batteryPauseSnapshot = paused;", pause);
        Assert.DoesNotContain("_batteryPauseSnapshot = _batteryPause.Pause(", pause);
    }
}
