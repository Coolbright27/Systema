using System.IO;
using Systema.Core;

namespace Systema.Tests;

/// <summary>
/// Starting with Windows used to pop "Running in the background. Double-click to open." at every
/// boot, kept by Windows 11 in the notification centre (audit #67). It's said once now. And the
/// end-of-boost notice said "Services restored to normal" though boosts stopped pausing services
/// long ago (audit #68). 0.7.383.
/// </summary>
public class StartupNoticeRulesTests
{
    private static string Src(params string[] parts)
    {
        string dir = AppContext.BaseDirectory;
        while (!Directory.Exists(Path.Combine(dir, "src", "Systema"))) dir = Directory.GetParent(dir)!.FullName;
        return File.ReadAllText(Path.Combine(new[] { dir, "src", "Systema" }.Concat(parts).ToArray())).Replace("\r\n", "\n");
    }

    [Fact]
    public void Rules_AreInThisOrder() =>
        Assert.Equal(new[] { "The window opens", "Already said once", "First start in the background" },
                     StartupNoticeRules.RuleNames);

    [Theory]
    [InlineData(false, false, false, "The window opens")]
    [InlineData(false, true,  false, "The window opens")]
    [InlineData(true,  true,  false, "Already said once")]
    [InlineData(true,  false, true,  "First start in the background")]
    public void SaidOnce_OnlyWhenNoWindowOpens(bool silent, bool shownBefore, bool show, string rule) =>
        Assert.Equal(new StartupNoticeDecision(show, rule),
                     StartupNoticeRules.Decide(new StartupNoticeFacts(silent, shownBefore)));

    [Fact]
    public void Startup_AsksTheRules_AndRemembersItWasShown()
    {
        string app = Src("App.xaml.cs");
        Assert.Contains("StartupNoticeRules.Decide(new StartupNoticeFacts(\n                SilentStart: silent, ShownBefore: settingsService.BackgroundNoticeShown));", app);

        int show = app.IndexOf("if (notice.Show)", StringComparison.Ordinal);
        Assert.True(show > 0);
        var block = app[show..app.IndexOf('}', show)];
        Assert.Contains("Running in the background. Double-click to open.", block);
        Assert.Contains("settingsService.BackgroundNoticeShown = true;", block);

        // Only there: no other path shows it unconditionally.
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(app, "Running in the background\\. Double-click"));
    }

    [Fact]
    public void BoostEnd_SaysWhatReallyHappened()
    {
        string boost = Src("Services", "GameBoosterService.cs");
        Assert.DoesNotContain("Services restored to normal.", boost);
        Assert.Contains("\"Game Boost ended\", \"Everything Game Boost changed is back to normal.\"", boost);
    }

    // Service cleanup's card promised a restore point that was never made (audit #35).
    [Fact]
    public void ServiceCleanup_MakesTheRestorePointItPromises()
    {
        string vm = Src("ViewModels", "ServicesViewModel.cs");
        int start = vm.IndexOf("private async Task RunPrivacyToggleAsync(bool turnOn)", StringComparison.Ordinal);
        Assert.True(start > 0);
        string body = vm[start..vm.IndexOf("await DoRefreshAsync();", start, StringComparison.Ordinal)];

        int skip    = body.IndexOf("if (!_settings.SkipRestorePoint)\n                {", StringComparison.Ordinal);
        int restore = body.IndexOf("_restoreService.CreateAsync(\"Systema - Before service cleanup\")", StringComparison.Ordinal);
        int cleanup = body.IndexOf("DisableRecommendedServicesAsync(", StringComparison.Ordinal);
        Assert.True(skip > 0 && restore > skip && cleanup > restore);
        Assert.Contains("StatusMessage = restoreNote == null ? result.Message : $\"{result.Message} {restoreNote}\";", body);

        Assert.Contains("Text=\"A restore point is made first, unless you skip them in Settings.\"", Src("Views", "ServicesView.xaml"));
    }
}
