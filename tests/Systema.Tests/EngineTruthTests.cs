using System.IO;
using System.Text.RegularExpressions;
using Systema.Services;
using Systema.ViewModels;
using static Systema.Services.SystemStabilityService;

namespace Systema.Tests;

/// <summary>
/// Engine switches that did nothing (0.7.393), each checked before it was changed:
///   * Maximum system responsiveness wrote SystemResponsiveness = 0. Microsoft: "Values below 10 and
///     above 100 are clamped to 20." On the dev PC the registry held 0 and MMCSS itself reported 20.
///     It now writes 10, the fastest Windows honours, and shows what Windows is really using.
///   * Input hook timeout wrote LowLevelHooksTimeout = 1000. Microsoft: since Windows 10 1709 "The
///     maximum timeout value the system allows is 1000 milliseconds." Retired.
///   * Instant app focus wrote ForegroundLockTimeout = 0. A launched app may always take the
///     foreground; 0 only let any app take focus while you type, and on the dev PC Windows' live
///     value was 2147483647 anyway. Retired.
/// Plus card text that said something untrue (item 5).
/// </summary>
public class EngineTruthTests
{
    private static string Src(params string[] parts)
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

    // ── Maximum system responsiveness: 10 ───────────────────────────────────

    [Fact]
    public void MaxResponsiveness_WritesTheFastestWindowsHonours()
    {
        Assert.Equal(10, SystemResponsivenessFastest);
        Assert.Equal(10, MaxResponsiveness.Value);
        Assert.Equal(20, MaxResponsiveness.WindowsDefault);
        Assert.True(MaxResponsiveness.IsSystemas(0));   // an older version's 0 is still Systema's, so it's moved and undone

        // A PC an older version set to 0, with no record: turning it off gives Windows' 20 back.
        Assert.Equal((RestoreOutcome.WindowsDefault, (object?)20), PlanRestore(live: 0, record: null, MaxResponsiveness));
    }

    [Theory]
    [InlineData(true,  10,   "Windows is using 10, the fastest it allows.")]
    [InlineData(true,  20,   "Windows is using 20 until you restart, then 10.")]
    [InlineData(false, 20,   "Windows is using 20.")]
    [InlineData(true,  null, "")]   // Windows wouldn't say: no line
    public void MaxResponsiveness_ShowsWhatWindowsIsReallyUsing(bool on, int? usingNow, string line) =>
        Assert.Equal(line, TaskSleepViewModel.ResponsivenessStatus(on, usingNow));

    // Asked of MMCSS itself, on this PC: any answer is a value Windows honours (10..100, in tens).
    [Fact]
    public void TheValueWindowsUses_IsAskedOfWindows()
    {
        int? now = new SystemStabilityService().EffectiveSystemResponsiveness();
        if (now is int v) Assert.True(v is >= 10 and <= 100 && v % 10 == 0, $"MMCSS said {v}");
        Assert.Contains("AvQuerySystemResponsiveness", Src("Services", "SystemStabilityService.cs"));
    }

    [Fact]
    public void MaxResponsiveness_CardsSayWhatItReallyDoes()
    {
        string view = Src("Views", "TaskSleepView.xaml");
        Assert.Contains("from 20% to 10%", view);
        Assert.Contains("Windows treats anything below 10 as 20", view);
        Assert.Contains("Text=\"{Binding MaxResponsivenessStatus, Mode=OneWay}\"", view);
        Assert.DoesNotContain("reserve to 0", view);
        Assert.Contains("\"SystemResponsiveness 10, the fastest Windows allows\"", Src("ViewModels", "DashboardViewModel.cs"));
    }

    // ── The two retired switches ────────────────────────────────────────────

    [Fact]
    public void TheRetiredSwitches_AreGone()
    {
        string view = Src("Views", "TaskSleepView.xaml");
        Assert.DoesNotContain("Header=\"Instant app focus\"", view);
        Assert.DoesNotContain("Header=\"Input hook timeout\"", view);
        Assert.DoesNotContain("InstantAppFocusEnabled", view);
        Assert.DoesNotContain("InputHookTimeoutEnabled", view);

        string rules = Src("Core", "RecommendationRules.cs");
        Assert.DoesNotContain("[\"InstantAppFocus\"]", rules);
        Assert.DoesNotContain("[\"InputHookTimeout\"]", rules);
        Assert.DoesNotContain("\"Instant app focus\"", Src("Core", "SettingsSearchIndex.cs"));

        // Nothing can turn them on any more.
        string svc = Src("Services", "SystemStabilityService.cs");
        Assert.DoesNotContain("EnableInstantAppFocusAsync", svc);
        Assert.DoesNotContain("EnableInputHookTimeoutAsync", svc);
        Assert.DoesNotContain("IsInstantAppFocusEnabled", Body(Src("ViewModels", "TaskSleepViewModel.cs"), "private Task ApplyResponsivenessAsync()"));
    }

    [Fact]
    public void WhatTheyChanged_IsPutBackOnce_AndOnUninstall()
    {
        string svc = Src("Services", "SystemStabilityService.cs");
        string retire = Body(svc, "public async Task RetireDeadTweaksAsync()");
        Assert.Contains("await DisableInstantAppFocusAsync();", retire);    // through its record (PlanRestore)
        Assert.Contains("await DisableInputHookTimeoutAsync();", retire);   // both hives

        string vm = Src("ViewModels", "TaskSleepViewModel.cs");
        Assert.Contains("if (key.GetValue(\"InstantAppFocusEnabled\") != null || key.GetValue(\"InputHookTimeoutEnabled\") != null)", vm);
        string once = Body(vm, "private async Task RetireDeadTweaksOnceAsync()");
        int put  = once.IndexOf("await _stability.RetireDeadTweaksAsync();", StringComparison.Ordinal);
        int gone = once.IndexOf("DeleteValue(\"InstantAppFocusEnabled\"", StringComparison.Ordinal);
        Assert.True(put >= 0 && gone > put, "the saved switches go only after what they changed is put back");

        string all = Body(svc, "public async Task RestoreEngineTweaksAsync()");
        Assert.Contains("DisableInstantAppFocusAsync", all);
        Assert.Contains("DisableInputHookTimeoutAsync", all);
    }

    // ── Card text that said something untrue ───────────────────────────────

    [Fact]
    public void SilenceNotifications_SaysWhatItReallyUses()
    {
        string view = Src("Views", "GameBoosterView.xaml");
        Assert.Contains("using the Notifications switch in Settings (not Do Not Disturb)", view);
        Assert.DoesNotContain("Turns on Do Not Disturb", view);
    }

    [Fact]
    public void TimerResolution_SaysAutoPilotTurnsItOnForDesktops()
    {
        string view = Src("Views", "GraphicsView.xaml");
        Assert.Contains("With Auto Pilot on, desktop PCs get it turned on", view);
        Assert.DoesNotContain("changes nothing until you turn it on", view);
    }

    [Fact]
    public void GpuScheduling_IsAboutScheduling_NotMemory()
    {
        string view = Src("Views", "GraphicsView.xaml");
        Assert.Contains("Lets the GPU schedule its own work", view);
        Assert.DoesNotContain("memory scheduling", view);
    }

    [Fact]
    public void NoTelemetryPro_MentionsTheManagedNotice()
    {
        Assert.Contains("say they're managed by your organization", Src("Views", "ServicesView.xaml"));
    }

    [Fact]
    public void WindowTitles_HaveNoEmDashes()
    {
        string dir = AppContext.BaseDirectory;
        while (!Directory.Exists(Path.Combine(dir, "src", "Systema"))) dir = Directory.GetParent(dir)!.FullName;
        foreach (var f in Directory.GetFiles(Path.Combine(dir, "src", "Systema", "Views"), "*.xaml"))
            foreach (Match m in Regex.Matches(File.ReadAllText(f), "Title=\"([^\"]*)\""))
                Assert.DoesNotContain("—", m.Groups[1].Value);
    }
}
