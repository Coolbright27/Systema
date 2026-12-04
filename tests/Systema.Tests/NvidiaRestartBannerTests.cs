// NvidiaRestartBannerTests.cs
//
// The NVIDIA page's "restart your PC" banner must mean exactly that a restart is pending. Only GPU
// power management (PowerMizer registry values, read when the driver starts) needs one. The power
// management mode is a live NVAPI setting, and showing the banner for it told people to restart for
// nothing (fixed 0.7.370).
//
// Source-scan (not reflection) because Application Control blocks loading Systema.dll into the
// test host on this machine.

using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace Systema.Tests;

public class NvidiaRestartBannerTests
{
    private static string RepoRoot()
    {
        var asmDir = Path.GetDirectoryName(typeof(NvidiaRestartBannerTests).Assembly.Location)!;
        return Path.GetFullPath(Path.Combine(asmDir, "..", "..", "..", "..", ".."));
    }

    private static string Read(params string[] parts)
    {
        var path = Path.GetFullPath(Path.Combine(new[] { RepoRoot() }.Concat(parts).ToArray()));
        Assert.True(File.Exists(path), $"Expected file not found: {path}");
        return File.ReadAllText(path);
    }

    // From a member's signature to its closing brace at member indentation.
    private static string Body(string src, string signature)
    {
        int start = src.IndexOf(signature, System.StringComparison.Ordinal);
        Assert.True(start > 0, $"'{signature}' not found");
        return src[start..src.IndexOf("\n    }", start, System.StringComparison.Ordinal)];
    }

    private static string ViewModel() => Read("src", "Systema", "ViewModels", "NvidiaGpuViewModel.cs");

    [Fact]
    public void ThePowerManagementModeNeverShowsTheBanner()
    {
        var vm = ViewModel();
        foreach (var handler in new[] { "partial void OnPowerModeAcChanged(uint value)",
                                        "partial void OnPowerModeBatteryChanged(uint value)",
                                        "private void Apply(TweakResult result, string what)" })
        {
            Assert.DoesNotContain("ShowRebootHint", Body(vm, handler));
            Assert.DoesNotContain("UpdateRebootHint", Body(vm, handler));
        }
    }

    [Fact]
    public void OnlyOnePlaceDecidesTheBanner()
    {
        var vm = ViewModel();

        // A "ShowRebootHint = true" after each write is how it ended up on a setting that applies
        // straight away, and on failed writes too.
        Assert.Single(Regex.Matches(vm, @"ShowRebootHint\s*="));
        Assert.Contains("ShowRebootHint = now != _settings.NvidiaBootMaxPerformance;",
                        Body(vm, "private void UpdateRebootHint()"));
    }

    [Fact]
    public void EveryGpuPowerManagementChangeRechecksIt()
    {
        var vm = ViewModel();
        Assert.Contains("UpdateRebootHint();", Body(vm, "partial void OnPowerSavingOnChanged(bool value)"));
        Assert.Contains("UpdateRebootHint();", Body(vm, "private void ResetSetting(string? id)"));
        Assert.Contains("UpdateRebootHint();", Body(vm, "private void ReadPowerSaving()"));

        // Launch, Re-detect and Revert all read through ReadPowerSaving, and so does the page's
        // refresh, which picks up writes made elsewhere (Home's suggestion, the startup re-apply).
        Assert.Contains("ReadPowerSaving();", Body(vm, "private void LoadFromRegistry()"));
        Assert.Contains("ReadPowerSaving();", Body(vm, "public async Task RefreshAsync()"));
    }

    [Fact]
    public void ItComparesAgainstWhatThisBootStartedWith()
    {
        var vm = ViewModel();
        string m = Body(vm, "private void UpdateRebootHint()");

        // Kept in memory only, the banner vanished whenever Systema restarted before the PC did, and
        // stayed up after the change was undone. The state the driver started with is saved along
        // with the boot it belongs to, so both cases come out right.
        Assert.Contains("Environment.TickCount64", m);
        Assert.Contains("_settings.NvidiaBootTicks", m);
        Assert.Contains("_settings.NvidiaBootMaxPerformance = now;", m);
        Assert.Contains("TimeSpan.TicksPerMinute", m);

        var settings = Read("src", "Systema", "Services", "SettingsService.cs");
        Assert.Contains("public long NvidiaBootTicks", settings);
        Assert.Contains("public bool NvidiaBootMaxPerformance", settings);
    }

    [Fact]
    public void TheBannerNamesTheSettingThatNeedsTheRestart()
    {
        var view = Read("src", "Systema", "Views", "NvidiaView.xaml");
        Assert.Contains("Text=\"Restart your PC to finish applying the GPU power management change.\"", view);
        Assert.DoesNotContain("NVIDIA power changes take effect after you restart your PC.", view);
    }
}
