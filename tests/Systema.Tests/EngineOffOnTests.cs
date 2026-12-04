// EngineOffOnTests.cs
//
// #23  Turning the Systema Engine off and on again turned every engine switch back on, including
//      the ones you had turned off. Now turning it on puts back exactly the switches you had on:
//      the off path never changes your choices, and the on path no longer resets them.

using System;
using System.IO;
using System.Linq;
using Xunit;

namespace Systema.Tests;

public class EngineOffOnTests
{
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

    private static readonly string Vm = Read("ViewModels", "TaskSleepViewModel.cs");

    private static readonly string[] Choices =
    {
        "_wantForegroundBoost", "_wantInstantStartupApps", "_wantMaxResponsiveness",
        "_wantNetworkThrottlingOff", "_wantPowerThrottlingOff", "_wantFastAppClose", "_wantKeepKernelInRam",
        "_wantFasterShutdown", "_wantServiceShutdownFast", "_wantFastStartupOff",
        "_wantBackgroundAppsOff",   // Instant app focus and Input hook timeout were retired in 0.7.393
    };

    [Fact]
    public void TurningTheEngineOnOrOffNeverOverwritesYourChoices()
    {
        string onChanged = Body(Vm, "partial void OnIsEnabledChanged(bool value)");
        foreach (var choice in Choices)
            Assert.DoesNotContain($"{choice} =", onChanged);
    }

    [Fact]
    public void TurningTheEngineOnPutsBackWhatYouHadOn()
    {
        string onChanged = Body(Vm, "partial void OnIsEnabledChanged(bool value)");
        Assert.Contains("_ = ApplyResponsivenessAsync();", onChanged);

        // The apply touches only the switches you want on.
        string apply = Body(Vm, "private Task ApplyResponsivenessAsync()");
        foreach (var choice in Choices.Where(c => c != "_wantMaxResponsiveness"))
            Assert.Contains($"if ({choice}", apply);
        Assert.Contains("if (_wantMaxResponsiveness)", apply);
    }

    // The off path greys the switches with their handlers suppressed, so it can't record "off"
    // as your choice either.
    [Fact]
    public void TurningTheEngineOffDoesntRecordTheSwitchesAsOff()
    {
        string onChanged = Body(Vm, "partial void OnIsEnabledChanged(bool value)");
        int suppress = onChanged.IndexOf("_loadingSettings = true;", StringComparison.Ordinal);
        int greyed   = onChanged.IndexOf("ForegroundBoostEnabled      = false;", StringComparison.Ordinal);
        int restore  = onChanged.IndexOf("_loadingSettings = false;", StringComparison.Ordinal);
        Assert.True(suppress > 0 && greyed > suppress && restore > greyed);

        // Every switch's handler ignores changes made while settings are suppressed.
        string handler = Body(Vm, "partial void OnBackgroundAppsOffEnabledChanged(bool value)");
        Assert.Contains("if (_loadingSettings) return;", handler);
    }
}
