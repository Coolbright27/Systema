using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Systema.Services;
using Systema.Views;

namespace Systema.Tests;

/// <summary>
/// The activity log window (0.7.381) is a standard Windows window: Windows' own title bar, the
/// theme's colours in light and dark, a "Show" filter instead of ALL/INFO/WARN/ERROR pills, and an
/// icon plus the level's name on each row. Pins the look and that the window really builds and
/// renders (a bad resource reference compiles fine and crashes at runtime). Uses sample entries,
/// never the real log.
///
/// Set SYSTEMA_RENDER_PREVIEW to a folder to also save dark and light PNGs of the window.
/// </summary>
[Collection(nameof(PageRenderCollection))]
public class ActivityLogWindowTests
{
    private const string InfoIcon    = "";
    private const string WarningIcon = "";
    private const string ErrorIcon   = "";

    private static string Src(params string[] parts)
    {
        string dir = AppContext.BaseDirectory;
        while (!Directory.Exists(Path.Combine(dir, "src", "Systema"))) dir = Directory.GetParent(dir)!.FullName;
        return File.ReadAllText(Path.Combine(new[] { dir, "src", "Systema" }.Concat(parts).ToArray()));
    }

    private static readonly DateTime T0 = new(2026, 11, 29, 16, 20, 5, 120);

    private static IReadOnlyCollection<LogEntry> Sample() => new[]
    {
        new LogEntry(T0,                      LogLevel.Info,    "ThemeManager", "Theme: dark, accent #60CDFF"),
        new LogEntry(T0.AddMilliseconds(840), LogLevel.Info,    "TaskSleep",    "Napping msedgewebview2 (PID 11872): minimized for 2 min"),
        new LogEntry(T0.AddSeconds(3),        LogLevel.Warning, "DnsService",   "Could not read the DNS servers for Wi-Fi: access denied"),
        new LogEntry(T0.AddSeconds(9),        LogLevel.Info,    "GameBooster",  "Game Boost started for game.exe"),
        new LogEntry(T0.AddSeconds(12),       LogLevel.Error,   "NvapiService", "NvAPI_DRS_SaveSettings failed: NVAPI_ERROR (-1)"),
        new LogEntry(T0.AddSeconds(15),       LogLevel.Fatal,   "CrashGuard",   "Unhandled exception on the UI thread", "at Systema.Views.Sample()"),
    };

    // ── Windows-native look ────────────────────────────────────────────────

    [Fact]
    public void Window_UsesWindowsTitleBarAndTheTheme()
    {
        string xaml = Src("Views", "DiagnosticsReportWindow.xaml");
        string code = Src("Views", "DiagnosticsReportWindow.xaml.cs");

        Assert.Contains("WindowStyle=\"SingleBorderWindow\"", xaml);
        Assert.Contains("Background=\"{DynamicResource BgPrimaryBrush}\"", xaml);
        Assert.Contains("ThemeManager.FollowTheme(this)", code);
        Assert.Contains("Style=\"{StaticResource PrimaryButton}\"", xaml);   // one accent button

        // Nothing of the old custom look: its own title bar, shouting pills, LIVE badge, glows, emoji
        foreach (var gone in new[] { "WindowStyle=\"None\"", "WindowChrome", "TitleBar_MouseDown", "DragMove",
                                     "\"ALL\"", "\"INFO\"", "\"WARN\"", "\"ERROR\"", "\"LIVE\"", "DropShadowEffect",
                                     "Consolas", "✕", "✓", "DwmSetWindowAttribute" })
        {
            Assert.DoesNotContain(gone, xaml);
            Assert.DoesNotContain(gone, code);
        }

        // Every colour comes from the theme, so light mode works
        Assert.DoesNotMatch(@"=""#[0-9A-Fa-f]{3,8}""", xaml);
        Assert.DoesNotContain("SolidColorBrush", code);
        Assert.DoesNotContain("Color.FromRgb", code);
        Assert.Equal(1, xaml.Split("PrimaryButton").Length - 1);
    }

    // ── What the list shows ─────────────────────────────────────────────────

    [Fact]
    public void Show_ErrorsIncludeCrashes_AndSearchLooksEverywhere()
    {
        var all = Sample();
        Assert.Equal(6, DiagnosticsReportWindow.Shown(all, null, "").Count);
        Assert.Equal(3, DiagnosticsReportWindow.Shown(all, LogLevel.Info, "").Count);
        Assert.Single(DiagnosticsReportWindow.Shown(all, LogLevel.Warning, ""));
        Assert.Equal(new[] { LogLevel.Error, LogLevel.Fatal },
                     DiagnosticsReportWindow.Shown(all, LogLevel.Error, "").Select(e => e.Level));

        Assert.Single(DiagnosticsReportWindow.Shown(all, null, "dns"));        // source and message
        Assert.Single(DiagnosticsReportWindow.Shown(all, null, "FATAL"));      // the level's name
        Assert.Empty(DiagnosticsReportWindow.Shown(all, LogLevel.Info, "nvapi"));
        Assert.Equal(6, DiagnosticsReportWindow.Shown(all, null, "   ").Count);
    }

    [Fact]
    public void Problems_CountErrorsWithCrashes_AndWarnings()
    {
        Assert.Equal("2 errors, 1 warning", DiagnosticsReportWindow.Problems(Sample()));
        Assert.Equal("", DiagnosticsReportWindow.Problems(Sample().Where(e => e.Level == LogLevel.Info).ToList()));
        Assert.Equal("1 error", DiagnosticsReportWindow.Problems(new[] { new LogEntry(T0, LogLevel.Fatal, "CrashGuard", "x") }));
    }

    // ── Reading while it updates (0.7.383) ──────────────────────────────────
    // Every 2-second refresh used to rebuild the list and jump to the bottom, so scrolling up to read
    // or selecting a row lasted at most 2 seconds. The rows are now kept and only brought up to date.

    private static LogEntry E(int second, string message) => new(T0.AddSeconds(second), LogLevel.Info, "Test", message);

    [Fact]
    public void UpdateRows_AddsOnlyTheNewOnes()
    {
        var (a, b, c) = (E(0, "a"), E(1, "b"), E(2, "c"));
        var rows = new List<LogEntry> { a, b };
        Assert.Equal(0, DiagnosticsReportWindow.UpdateRows(rows, new[] { a, b, c }));
        Assert.Equal(new[] { a, b, c }, rows);
    }

    [Fact]
    public void UpdateRows_DropsWhatLeftTheLog()
    {
        var (a, b, c, d) = (E(0, "a"), E(1, "b"), E(2, "c"), E(3, "d"));
        var rows = new List<LogEntry> { a, b, c };
        Assert.Equal(2, DiagnosticsReportWindow.UpdateRows(rows, new[] { c, d }));
        Assert.Equal(new[] { c, d }, rows);
    }

    [Fact]
    public void UpdateRows_NothingNew_ChangesNothing()
    {
        var (a, b) = (E(0, "a"), E(1, "b"));
        var rows = new List<LogEntry> { a, b };
        Assert.Equal(0, DiagnosticsReportWindow.UpdateRows(rows, new[] { a, b }));
        Assert.Equal(new[] { a, b }, rows);
    }

    // Matched by reference: an identical-looking line is a different entry, and an empty list or one
    // the log has moved past can't be lined up, so the window starts over.
    [Fact]
    public void UpdateRows_StartsOverWhenItCantLineThemUp()
    {
        Assert.Null(DiagnosticsReportWindow.UpdateRows(new List<LogEntry> { E(0, "a") }, new[] { E(0, "a") }));
        Assert.Null(DiagnosticsReportWindow.UpdateRows(new List<LogEntry>(), new[] { E(0, "a") }));
        var (a, b, c, x) = (E(0, "a"), E(1, "b"), E(2, "c"), E(3, "x"));
        Assert.Null(DiagnosticsReportWindow.UpdateRows(new List<LogEntry> { a, b, c }, new[] { x, b, c }));   // a row changed mid-list
    }

    [Fact]
    public void Refreshing_KeepsTheRowsAndTheSelection()
    {
        PageRender.OnSta(() =>
        {
            PageRender.UseTheme();
            var (win, _) = Build();
            var first = Sample().ToList();
            win.ShowEntries(first);
            win.LogListBox.SelectedItem = first[2];

            // Two new entries: the same rows stay, the new ones are added, the selection holds.
            var newer = first.Concat(new[] { E(20, "new 1"), E(21, "new 2") }).ToList();
            win.ShowEntries(newer);
            Assert.Equal(8, win.LogListBox.Items.Count);
            Assert.Same(first[0], win.LogListBox.Items[0]);
            Assert.Same(first[2], win.LogListBox.SelectedItem);
            Assert.Equal("8 entries", win.CountText.Text);

            // The log dropped its two oldest: they leave the top, nothing else moves.
            win.ShowEntries(newer.Skip(2).ToList());
            Assert.Equal(6, win.LogListBox.Items.Count);
            Assert.Same(first[2], win.LogListBox.Items[0]);
            Assert.Same(first[2], win.LogListBox.SelectedItem);
        });
    }

    // ── It really builds and renders ────────────────────────────────────────

    /// <summary>Builds the window and lays its client area out at its opening size, never shown.</summary>
    private static (DiagnosticsReportWindow Win, Border Root) Build()
    {
        var win = new DiagnosticsReportWindow();
        var content = (FrameworkElement)win.Content;
        win.Content = null;
        var root = new Border { Child = content, Width = 984, Height = 721 };   // 1000 x 760 less the frame
        root.SetResourceReference(Border.BackgroundProperty, "BgPrimaryBrush");
        win.ShowEntries(Sample());
        root.Measure(new Size(root.Width, root.Height));
        root.Arrange(new Rect(0, 0, root.Width, root.Height));
        root.UpdateLayout();
        return (win, root);
    }

    [Fact]
    public void Window_BuildsAndShowsEachLevelTheWindowsWay()
    {
        PageRender.OnSta(() =>
        {
            foreach (var palette in new[] { "Palette.Dark.xaml", "Palette.Light.xaml" })
            {
                PageRender.UseTheme(palette);
                var (win, root) = Build();
                var texts = PageRender.Texts(root);

                Assert.Equal("Activity log - Systema", win.Title);
                Assert.Equal(WindowStyle.SingleBorderWindow, win.WindowStyle);
                Assert.Contains("Activity log", texts);
                Assert.Contains("6 entries", texts);
                Assert.Contains("2 errors, 1 warning", texts);
                Assert.Contains("Search", texts);                       // the hint while the box is empty

                // An icon plus the level's name on every row, coloured from this theme
                Assert.Equal(3, texts.Count(t => t == InfoIcon));
                Assert.Single(texts, t => t == WarningIcon);
                Assert.Equal(2, texts.Count(t => t == ErrorIcon));
                foreach (var name in new[] { "Info", "Warning", "Error", "Fatal" }) Assert.Contains(name, texts);
                Color Theme(string key) => ((SolidColorBrush)root.FindResource(key)).Color;
                Color IconColour(string glyph) =>
                    ((SolidColorBrush)PageRender.Tree(root).OfType<TextBlock>().First(t => t.Text == glyph).Foreground).Color;
                Assert.Equal(Theme("AccentYellowBrush"), IconColour(WarningIcon));
                Assert.Equal(Theme("AccentRedBrush"),    IconColour(ErrorIcon));
                Assert.Equal(Theme("TextSecondaryBrush"), IconColour(InfoIcon));
                Assert.Equal(Theme("BgPrimaryBrush"), ((SolidColorBrush)win.Background).Color);

                // "Show" starts on everything; Errors lists errors and crashes only
                Assert.Equal("Everything", ((ComboBoxItem)win.FilterBox.SelectedItem).Content);
                win.FilterBox.SelectedIndex = 3;
                win.ShowEntries(Sample());
                Assert.Equal(2, win.LogListBox.Items.Count);
                Assert.Equal("2 entries", win.CountText.Text);
                Assert.Equal("2 errors, 1 warning", win.ErrorCountText.Text);   // problems still count everything
                win.FilterBox.SelectedIndex = 0;

                // Typing hides the "Search" hint and narrows the list; clearing brings both back
                win.SearchBox.Text = "dns";
                Assert.Equal(Visibility.Collapsed, win.SearchHint.Visibility);
                win.ShowEntries(Sample());
                Assert.Equal("1 entry", win.CountText.Text);
                win.SearchBox.Text = "";
                Assert.Equal(Visibility.Visible, win.SearchHint.Visibility);
            }

            if (PageRender.PreviewDir is not { } dir) return;
            foreach (var (palette, file) in new[] { ("Palette.Dark.xaml", "activity-log-dark.png"), ("Palette.Light.xaml", "activity-log-light.png") })
            {
                PageRender.UseTheme(palette);
                var (_, root) = Build();
                PageRender.SavePng((FrameworkElement)root.Child, Path.Combine(dir, file));
            }
        });
    }
}
