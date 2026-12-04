// GameBoostSwitchesTests.cs
//
// #32  Two Game Boost steps ran on every boost with no way to turn them off: the games
//      scheduling profile (its card went in 0.7.282) and network adapter power saving (its card
//      went in 0.7.152). Both settings stayed on by default. Their switches are back (0.7.394),
//      still on by default, and this guard fails the build if any step that's on by default ever
//      loses its switch again.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace Systema.Tests;

public class GameBoostSwitchesTests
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

    [Fact]
    public void EveryBoostStepThatsOnByDefaultHasASwitch()
    {
        string svc      = Read("Services", "GameBoosterService.cs");
        string settings = Read("Services", "SettingsService.cs");
        string vm       = Read("ViewModels", "GameBoosterViewModel.cs");
        string view     = Read("Views", "GameBoosterView.xaml");

        // Every "if (_settings.GameBoosterX) DoStep();" a boost runs.
        var steps = Regex.Matches(svc, @"if \(_settings\.(GameBooster\w+)\)\s+[A-Z]\w*\(\);")
                         .Select(m => m.Groups[1].Value).Distinct().ToList();
        Assert.Contains("GameBoosterGpuProfile", steps);
        Assert.Contains("GameBoosterNicPowerSaving", steps);

        var onByDefault = new List<string>();
        var missing     = new List<string>();
        foreach (string s in steps)
        {
            string prop = Body(settings, $"public bool {s}\n");
            if (!prop.Contains("defaultValue: true", StringComparison.Ordinal)) continue;   // off unless switched on
            onByDefault.Add(s);

            var vmProp = Regex.Match(vm, $@"_settings\.{s}\s*=\s*(\w+);");
            if (!vmProp.Success || !view.Contains($"IsChecked=\"{{Binding {vmProp.Groups[1].Value}, Mode=TwoWay}}\"", StringComparison.Ordinal))
                missing.Add(s);
        }

        Assert.Contains("GameBoosterGpuProfile", onByDefault);
        Assert.Contains("GameBoosterNicPowerSaving", onByDefault);
        Assert.True(missing.Count == 0, "Boost steps that are on by default with no switch on the page: " + string.Join(", ", missing));
    }

    [Fact]
    public void TheTwoReturningSwitchesStayOnByDefault()
    {
        string settings = Read("Services", "SettingsService.cs");
        Assert.Contains("defaultValue: true", Body(settings, "public bool GameBoosterGpuProfile\n"));
        Assert.Contains("defaultValue: true", Body(settings, "public bool GameBoosterNicPowerSaving\n"));
    }

    [Fact]
    public void TheAdapterCardSaysWhenWindowsReadsIt()
    {
        // It writes each adapter's saved power setting, which Windows reads when the adapter
        // starts. On a Modern Standby laptop the Wi-Fi has no live "turn off to save power"
        // setting at all. The card mustn't promise more than that.
        string view = Read("Views", "GameBoosterView.xaml");
        Assert.Contains("Windows reads this setting when an adapter starts, so during a game it may not change anything.", view);
    }
}
