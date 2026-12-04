// BackgroundAppsRulesTests.cs
//
// #58  "Disable background Store apps" was on for everyone with the engine on, and "Recommended" on
//      every PC. It stops Phone Link, Mail and other Store apps getting notifications and syncing
//      while they're closed, and Windows 11 has no setting left that shows why. Since 0.7.378 it's
//      off by default; everyone it was on for gets Windows' own setting back once, and Today says
//      so (Core/BackgroundAppsRules.cs).

using System;
using System.IO;
using System.Linq;
using Systema.Core;
using Xunit;

namespace Systema.Tests;

public class BackgroundAppsRulesTests
{
    [Fact]
    public void Rules_RunInThisOrder() => Assert.Equal(new[]
    {
        "Already moved to the new default",
        "Store apps already run in the background",
        "Kept out of the background by the old default",
    }, BackgroundAppsRules.RuleNames.ToArray());

    [Theory]
    //          moved   off now → step        rule
    [InlineData(true,   true,   "Nothing",  "Already moved to the new default")]       // once only: a later choice stays
    [InlineData(true,   false,  "Nothing",  "Already moved to the new default")]
    [InlineData(false,  false,  "Remember", "Store apps already run in the background")]
    [InlineData(false,  true,   "HandBack", "Kept out of the background by the old default")]
    public void Decide(bool alreadyMoved, bool turnedOffNow, string step, string rule)
    {
        var d = BackgroundAppsRules.Decide(new BackgroundAppsFacts(alreadyMoved, turnedOffNow));
        Assert.Equal((step, rule), (d.Step.ToString(), d.Rule));
    }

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

    [Fact]
    public void ItsOffByDefault_AndNotRecommendedOnAnyPc()
    {
        Assert.False(BackgroundAppsRules.DefaultOn);
        foreach (var pc in new[]
                 {
                     new PcProfile(IsLaptop: true,  RamMb: 16_384, HasNvidiaGpu: true,  HasIntelIgpu: true,  IsHybridCpu: true),
                     new PcProfile(IsLaptop: false, RamMb: 32_768, HasNvidiaGpu: false, HasIntelIgpu: false, IsHybridCpu: false),
                 })
            Assert.False(RecommendationRules.For("BackgroundAppsOff", pc).IsRecommended);

        Assert.Contains("private bool _wantBackgroundAppsOff    = BackgroundAppsRules.DefaultOn;", Vm);
        Assert.Contains("ReadBool(key, \"BackgroundAppsOffEnabled\",    BackgroundAppsRules.DefaultOn)", Vm);
    }

    // Turning the engine off and on keeps every switch as you set it (0.7.379, audit #23), so it
    // never turns this one on by itself.
    [Fact]
    public void TurningTheEngineBackOnLeavesItAsYouSetIt()
    {
        string onChanged = Body(Vm, "partial void OnIsEnabledChanged(bool value)");
        Assert.DoesNotContain("_wantBackgroundAppsOff =", onChanged);
    }

    [Fact]
    public void TheMoveRunsOnceBeforeTheEngineAppliesItsTweaks()
    {
        int ctor  = Vm.IndexOf("public TaskSleepViewModel()", StringComparison.Ordinal);
        int load  = Vm.IndexOf("LoadSettings();", ctor, StringComparison.Ordinal);
        int move  = Vm.IndexOf("MoveBackgroundAppsToNewDefault();", ctor, StringComparison.Ordinal);
        int apply = Vm.IndexOf("_ = ApplyResponsivenessAsync();", ctor, StringComparison.Ordinal);
        Assert.True(ctor > 0 && load > ctor && move > load && apply > move, "the move must run after loading and before the apply");

        string body = Body(Vm, "private void MoveBackgroundAppsToNewDefault()");
        Assert.Contains("BackgroundAppsRules.Decide(new BackgroundAppsFacts(", body);
        Assert.Contains("key.SetValue(BackgroundAppsRules.MovedMarker, 1, RegistryValueKind.DWord);", body);
        // The engine's own undo: what Windows had before Systema goes back (if that was off, it stays off).
        Assert.Contains("await _stability.DisableBackgroundAppsOffAsync();", body);
        // Today only says so when Store apps really can run in the background again.
        Assert.Contains("if (!_stability.IsBackgroundAppsDisabled())", body);
    }

    [Fact]
    public void TheCardSaysWhatStopsWorking()
    {
        string page = Read("Views", "TaskSleepView.xaml");
        int a = page.IndexOf("Header=\"Disable background Store apps\"", StringComparison.Ordinal);
        Assert.True(a > 0);
        string card = page[a..(a + 1600)];
        Assert.Contains("Phone Link", card);
        Assert.Contains("they don't sync or show", card);
        Assert.Contains("Off unless you turn it on", card);
        Assert.DoesNotContain("—", card);
    }
}
