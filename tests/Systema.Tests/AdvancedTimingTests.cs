using System.IO;
using System.Windows.Controls;
using Systema.Core.Converters;
using Systema.Views;

namespace Systema.Tests;

/// <summary>
/// Systema Engine > Advanced timing &amp; caps (0.7.363): Settings rows under plain headings, pickers
/// that say their unit in words, and labels that match what the engine really does.
/// </summary>
[Collection(nameof(PageRenderCollection))]
public class AdvancedTimingTests
{
    [Theory]
    [InlineData(30, "seconds", "30 seconds")]
    [InlineData(1, "seconds", "1 second")]
    [InlineData(60, "seconds", "1 minute")]
    [InlineData(90, "seconds", "90 seconds")]
    [InlineData(300, "seconds", "5 minutes")]
    [InlineData(1, "minutes", "1 minute")]
    [InlineData(45, "minutes", "45 minutes")]
    [InlineData(60, "minutes", "1 hour")]
    [InlineData(120, "minutes", "2 hours")]
    [InlineData(3, "percent", "3%")]
    [InlineData(1, "apps", "1 app")]
    [InlineData(3, "apps", "3 apps")]
    [InlineData(32, "speed", "32 KB/s")]
    [InlineData(512, "speed", "512 KB/s")]
    public void PickerValues_ReadInWords(int value, string unit, string expected) =>
        Assert.Equal(expected, UnitLabels.Format(value, unit));

    private static string Section()
    {
        string dir = AppContext.BaseDirectory;
        while (!Directory.Exists(Path.Combine(dir, "src", "Systema"))) dir = Directory.GetParent(dir)!.FullName;
        string page = File.ReadAllText(Path.Combine(dir, "src", "Systema", "Views", "TaskSleepView.xaml"));
        int a = page.IndexOf("===== ADVANCED TIMING & CAPS =====", StringComparison.Ordinal);
        int b = page.IndexOf("===== NEVER-NAP LIST =====", a, StringComparison.Ordinal);
        Assert.True(a > 0 && b > a);
        return page[a..b];
    }

    [Fact]
    public void Section_MatchesWhatTheEngineDoes()
    {
        string s = Section();
        // Elevated processes are skipped by a permanent rule, so there's no switch that pretends otherwise.
        Assert.DoesNotContain("ElevatedProcessGuardEnabled", s);
        Assert.Contains("Text=\"Always on\"", s);
        // Minimized apps' deep-sleep wake has a picker (it had none, so deep sleep was invisible for them).
        Assert.Contains("MinimizeDeepSleepWakeIntervalMinutes", s);
        // "Regular naps" was wrong: those pickers only ever applied to minimized and hidden apps.
        Assert.DoesNotContain("Regular naps", s);
        Assert.Contains("Text=\"Minimized and hidden apps\"", s);
    }

    [Fact]
    public void Section_UsesSettingsRows_NotUppercaseLabelsAndUnitColumns()
    {
        string s = Section();
        foreach (var gone in new[] { "SectionLabel", "\"PROTECTION\"", "\"CPU CAP\"", "\"WAKE TIMING\"",
                                     "Text=\"sec\"", "Text=\"min\"", "Text=\"%\"", "Text=\"apps\"" })
            Assert.DoesNotContain(gone, s);
        Assert.Contains("Header=\"Hard CPU limit for sleeping apps\"", s);   // Ctrl+K search title
    }

    [Fact]
    public void HiddenNapDescription_DoesNotHardCodeTheDelay()
    {
        string dir = AppContext.BaseDirectory;
        while (!Directory.Exists(Path.Combine(dir, "src", "Systema"))) dir = Directory.GetParent(dir)!.FullName;
        string page = File.ReadAllText(Path.Combine(dir, "src", "Systema", "Views", "TaskSleepView.xaml"));
        Assert.DoesNotContain("fully covered for 5 minutes", page);
        Assert.DoesNotContain("under Wake Timing", page);
    }

    // 0.7.377: how much internet use keeps a busy app awake. The amount only shows while
    // "Internet usage wakes apps" is on, and both only while "Keep busy apps awake" is on.
    [Theory]
    //          keep busy  internet → switch shown  amount shown
    [InlineData(true,      true,       true,        true)]
    [InlineData(true,      false,      true,        false)]
    [InlineData(false,     true,       false,       false)]
    [InlineData(false,     false,      false,       false)]
    public void BusyApps_ShowOnlyWhileTheirSwitchesAreOn(bool keepBusyAwake, bool internetWakes, bool switchShown, bool amountShown)
    {
        PageRender.OnSta(() =>
        {
            PageRender.UseTheme();
            var m = FakeEngine.Sample();
            m.SkipBusyMinimizedApps  = keepBusyAwake;
            m.InternetUsageWakesApps = internetWakes;
            var page = new TaskSleepView { DataContext = m };
            PageRender.Host(page);
            var card = PageRender.Card(page, "Advanced timing & caps");

            bool Shown(string text) => PageRender.Tree(card).OfType<TextBlock>().Any(t =>
                t.Text == text && t.Visibility == System.Windows.Visibility.Visible &&
                PageRender.Ancestors(t).OfType<System.Windows.UIElement>().All(a => a.Visibility == System.Windows.Visibility.Visible));

            Assert.Equal(switchShown, Shown("Internet usage wakes apps"));
            Assert.Equal(switchShown, Shown("Busy apps"));
            Assert.Equal(amountShown, Shown("Wake apps using at least"));
            Assert.Equal(amountShown, Shown("512 KB/s"));
        });
    }

    [Fact]
    public void BusyApps_OffersTheFourAmounts()
    {
        string s = Section();
        Assert.Contains("Header=\"Internet usage wakes apps\"", s);   // Ctrl+K search title
        Assert.Contains("ItemsSource=\"{Binding InternetUsageWakeOptions}\"", s);
        Assert.Contains("SelectedItem=\"{Binding InternetUsageWakeKBps, Mode=TwoWay}\"", s);
        Assert.Contains("Style=\"{StaticResource SpeedPicker}\"", s);
        Assert.Equal(new[] { 32, 64, 128, 512 }, new Systema.Tests.FakeEngine().InternetUsageWakeOptions);
        Assert.Equal(Systema.Core.BusyAppRules.WakeAtPresetsKBps, new Systema.Tests.FakeEngine().InternetUsageWakeOptions);
    }

    [Fact]
    public void Section_LoadsAndShowsValuesInWords()
    {
        PageRender.OnSta(() =>
        {
            PageRender.UseTheme();
            var page = new TaskSleepView { DataContext = FakeEngine.Sample() };
            PageRender.Host(page);
            var card = PageRender.Card(page, "Advanced timing & caps");
            var texts = PageRender.Texts(card);

            // Selected values, as the closed pickers show them
            foreach (var shown in new[] { "1%", "3%", "3 apps", "5 minutes", "5 seconds", "2 minutes", "30 minutes", "1 hour", "512 KB/s" })
                Assert.Contains(shown, texts);
            Assert.Contains("Always on", texts);
            Assert.Contains("Minimized and hidden apps", texts);
            Assert.Contains("Busy apps", texts);
            Assert.True(PageRender.Tree(card).OfType<ComboBox>().Count() >= 11);

            if (PageRender.PreviewDir is not { } dir) return;
            foreach (var (palette, file) in new[] { ("Palette.Dark.xaml", "advanced-dark.png"), ("Palette.Light.xaml", "advanced-light.png") })
            {
                PageRender.UseTheme(palette);
                var p = new TaskSleepView { DataContext = FakeEngine.Sample() };
                PageRender.Host(p);
                PageRender.SavePng(PageRender.Card(p, "Advanced timing & caps"), Path.Combine(dir, file));
            }
        });
    }
}
