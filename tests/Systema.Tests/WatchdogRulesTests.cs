// WatchdogRulesTests.cs
//
// #76  With "Keep Systema running" on, the watchdog started Systema again within 5 minutes of
//      Exit from the tray. Exit now pauses the watchdog task (switches it off, nothing else about
//      it changes) and the next start switches it back on. Core/WatchdogRules.cs decides both.

using System;
using System.IO;
using System.Linq;
using Systema.Core;
using Xunit;

namespace Systema.Tests;

public class WatchdogRulesTests
{
    private static WatchdogFacts F(bool keepOn = true, bool installed = true, bool enabled = true, bool paused = false)
        => new(keepOn, installed, enabled, paused);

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

    [Fact]
    public void RuleNamesAndOrderArePinned()
    {
        Assert.Equal(new[] { "There's no watchdog task", "It's already switched off", "You chose Exit" },
                     WatchdogRules.ExitRuleNames);
        Assert.Equal(new[] { "Keep Systema running is off", "The watchdog task is missing",
                             "Systema paused it when you chose Exit", "Nothing to change" },
                     WatchdogRules.StartRuleNames);
    }

    // ── Exit ─────────────────────────────────────────────────────────────────

    [Fact]
    public void ExitPausesARunningWatchdog()
    {
        var d = WatchdogRules.AtExit(F());
        Assert.Equal(WatchdogAction.Pause, d.Action);
        Assert.Equal("You chose Exit", d.Rule);
    }

    [Fact]
    public void ExitWithNoWatchdogDoesNothing()
        => Assert.Equal(WatchdogAction.Leave, WatchdogRules.AtExit(F(keepOn: false, installed: false, enabled: false)).Action);

    [Fact]
    public void ExitLeavesAWatchdogSomeoneElseSwitchedOff()
    {
        // Taking it over would make the next start switch on a task the user switched off.
        var d = WatchdogRules.AtExit(F(enabled: false));
        Assert.Equal(WatchdogAction.Leave, d.Action);
        Assert.Equal("It's already switched off", d.Rule);
    }

    // ── Start ────────────────────────────────────────────────────────────────

    [Fact]
    public void StartSwitchesBackOnWhatExitPaused()
    {
        var d = WatchdogRules.AtStart(F(enabled: false, paused: true));
        Assert.Equal(WatchdogAction.Resume, d.Action);
        Assert.Equal("Systema paused it when you chose Exit", d.Rule);
    }

    [Fact]
    public void StartNeverSwitchesOnATaskSystemaDidntPause()
        => Assert.Equal(WatchdogAction.Leave, WatchdogRules.AtStart(F(enabled: false, paused: false)).Action);

    [Fact]
    public void StartPutsBackAMissingTask()
    {
        // The self-heal from before: an update or a Windows reset wiped the task.
        Assert.Equal(WatchdogAction.Reinstall, WatchdogRules.AtStart(F(installed: false, enabled: false)).Action);
        Assert.Equal(WatchdogAction.Reinstall, WatchdogRules.AtStart(F(installed: false, enabled: false, paused: true)).Action);
    }

    [Fact]
    public void StartLeavesTaskSchedulerAloneWhenKeepRunningIsOff()
    {
        Assert.Equal(WatchdogAction.Leave, WatchdogRules.AtStart(F(keepOn: false, installed: false, enabled: false)).Action);
        Assert.Equal(WatchdogAction.Leave, WatchdogRules.AtStart(F(keepOn: false, enabled: false, paused: true)).Action);
    }

    [Fact]
    public void StartWithTheWatchdogAlreadyOnDoesNothing()
        => Assert.Equal(WatchdogAction.Leave, WatchdogRules.AtStart(F(paused: true)).Action);

    // ── Wiring ───────────────────────────────────────────────────────────────

    [Fact]
    public void TheTraysExitPausesTheWatchdogBeforeShuttingDown()
    {
        string app  = Read("App.xaml.cs");
        string exit = Body(app, "private void ExplicitShutdown()");
        int pause = exit.IndexOf("_watchdog.PauseForExit(", StringComparison.Ordinal);
        int stop  = exit.IndexOf("Shutdown(0)", StringComparison.Ordinal);
        Assert.True(pause > 0 && stop > pause, "Exit pauses the watchdog, then shuts down");
        Assert.Contains("_trayService.ExitRequested       += ExplicitShutdown;", app);
        Assert.Contains("watchdogService.CheckAtStart(settingsService);", app);
    }

    [Fact]
    public void PausingOnlySwitchesTheTaskAndNotesItOnlyWhenItWorked()
    {
        string svc = Read("Services", "WatchdogService.cs");
        string set = Body(svc, "public bool SetEnabled(bool enabled)");
        Assert.Contains("task.Enabled = enabled;", set);
        Assert.Contains("ReadState()", set);                       // read back
        Assert.DoesNotContain("Register", set);                    // its trigger and command never change

        string pause = Body(svc, "public void PauseForExit(SettingsService settings)");
        int ok   = pause.IndexOf("if (SetEnabled(false))", StringComparison.Ordinal);
        int note = pause.IndexOf("settings.WatchdogPausedByExit = true;", StringComparison.Ordinal);
        Assert.True(ok > 0 && note > ok, "the pause is noted only after Windows has the task switched off");
    }
}
