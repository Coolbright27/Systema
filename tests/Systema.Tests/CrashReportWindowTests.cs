using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Systema.Views;

namespace Systema.Tests;

/// <summary>
/// The crash report window (0.7.382) is a standard Windows window like the Activity log: Windows'
/// own title bar, the theme's colours in light and dark, Windows' error icon beside what happened,
/// a red error bar (a yellow warning one for a previous session's crash), and standard buttons.
/// Pins the look, that a fatal report closes Systema whichever way it is closed, and that all
/// three kinds really build and render (with sample data: no logging, no files).
///
/// Set SYSTEMA_RENDER_PREVIEW to a folder to also save dark and light PNGs.
/// </summary>
[Collection(nameof(PageRenderCollection))]
public class CrashReportWindowTests
{
    private static string Src(params string[] parts)
    {
        string dir = AppContext.BaseDirectory;
        while (!Directory.Exists(Path.Combine(dir, "src", "Systema"))) dir = Directory.GetParent(dir)!.FullName;
        return File.ReadAllText(Path.Combine(new[] { dir, "src", "Systema" }.Concat(parts).ToArray()));
    }

    // ── Windows-native look ────────────────────────────────────────────────

    [Fact]
    public void Window_UsesWindowsTitleBarAndTheTheme()
    {
        string xaml = Src("Views", "CrashReportWindow.xaml");
        string code = Src("Views", "CrashReportWindow.xaml.cs");

        Assert.Contains("WindowStyle=\"SingleBorderWindow\"", xaml);
        Assert.Contains("Background=\"{DynamicResource BgPrimaryBrush}\"", xaml);
        Assert.Contains("ThemeManager.FollowTheme(this)", code);

        // Nothing of the old custom look: its own title bar, shouting labels, glows, emoji
        foreach (var gone in new[] { "WindowStyle=\"None\"", "WindowChrome", "TitleBar_MouseDown", "DragMove",
                                     "\"ERROR\"", "\"SYSTEMA\"", "DropShadowEffect", "✕", "✓", "Copied!",
                                     "DwmSetWindowAttribute" })
        {
            Assert.DoesNotContain(gone, xaml);
            Assert.DoesNotContain(gone, code);
        }

        // Every colour comes from the theme, and a missing theme resource can't stop a crash
        // report from opening (a missing StaticResource throws; a DynamicResource doesn't).
        Assert.DoesNotMatch(@"=""#[0-9A-Fa-f]{3,8}""", xaml);
        Assert.DoesNotContain("{StaticResource", xaml);
        Assert.DoesNotContain("SolidColorBrush", code);
        Assert.Single(Regex.Matches(xaml, "PrimaryButton"));   // one accent button
    }

    // A fatal report closes Systema on every way out: its button, Windows' X, Alt+F4 and Esc. The X
    // and Alt+F4 never touch the button, so the shutdown lives in the Closed handler.
    [Fact]
    public void FatalReport_ShutsDownWhicheverWayItCloses()
    {
        string code = Src("Views", "CrashReportWindow.xaml.cs");
        int ctor   = code.IndexOf("public CrashReportWindow()", StringComparison.Ordinal);
        int closed = code.IndexOf("Closed += ", ctor, StringComparison.Ordinal);
        int show   = code.IndexOf("public static void ShowCrash", StringComparison.Ordinal);
        Assert.True(ctor > 0 && closed > ctor && closed < show);
        Assert.Contains("if (_isFatal) Application.Current?.Shutdown(1);", code[closed..show]);

        int click = code.IndexOf("private void Close_Click", StringComparison.Ordinal);
        string body = code[click..code.IndexOf('}', click)];
        Assert.Contains("Close();", body);
        Assert.DoesNotContain("Shutdown", body);

        Assert.Contains("IsCancel=\"True\"", Src("Views", "CrashReportWindow.xaml"));
    }

    // The previous-session report opens before the main window, so Windows' theme is read first.
    [Fact]
    public void Theme_IsReadBeforeThePreviousCrashReport()
    {
        string app = Src("App.xaml.cs");
        int theme = app.IndexOf("ThemeManager.Initialize();", StringComparison.Ordinal);
        int crash = app.IndexOf("CrashReportWindow.ShowPreviousCrash(", StringComparison.Ordinal);
        Assert.True(theme > 0 && crash > theme);
        Assert.Single(Regex.Matches(app, @"ThemeManager\.Initialize\(\);"));
    }

    [Theory]
    [InlineData("Memory — Load Error", "Memory, Load Error")]
    [InlineData("Background Task Exception", "Background Task Exception")]
    public void Place_ReadsWithoutADash(string context, string shown) =>
        Assert.Equal(shown, CrashReportWindow.Place(context));

    // ── It really builds and renders ────────────────────────────────────────

    private const string RecentLog =
        "[2026-11-29 19:30:01.120] [Info   ] [TaskSleep] Napping msedgewebview2 (PID 11872): minimized for 2 min\n" +
        "[2026-11-29 19:30:04.410] [Warning] [DnsService] Could not read the DNS servers for Wi-Fi: access denied";
    private const string ReportPath = @"C:\Users\Someone\AppData\Local\Systema\Logs\crash_20261129_193005.txt";
    private const string PreviousReport =
        "The previous session did not shut down cleanly.\nLast operation: Applying Game Boost\nStarted: 2026-11-29 19:29:58";

    private static Exception SampleException()
    {
        try
        {
            throw new InvalidOperationException("Sequence contains no elements",
                new NullReferenceException("Object reference not set to an instance of an object."));
        }
        catch (Exception ex) { return ex; }
    }

    /// <summary>Lays the window's client area out at its opening size, never shown.</summary>
    private static Border Host(Window win)
    {
        var content = (FrameworkElement)win.Content;
        win.Content = null;
        var root = new Border { Child = content, Width = 784, Height = 661 };   // 800 x 700 less the frame
        root.SetResourceReference(Border.BackgroundProperty, "BgPrimaryBrush");
        root.Measure(new Size(root.Width, root.Height));
        root.Arrange(new Rect(0, 0, root.Width, root.Height));
        root.UpdateLayout();
        return root;
    }

    [Fact]
    public void EachKind_BuildsWithItsOwnWordsAndColours()
    {
        PageRender.OnSta(() =>
        {
            foreach (var palette in new[] { "Palette.Dark.xaml", "Palette.Light.xaml" })
            {
                PageRender.UseTheme(palette);

                // Fatal: Windows' error icon and a red error bar, "Close Systema"
                var fatal = CrashReportWindow.Build(SampleException(), "Dispatcher Unhandled Exception", ReportPath, RecentLog, fatal: true);
                var root  = Host(fatal);
                var texts = PageRender.Texts(root);
                Color Theme(string key) => ((SolidColorBrush)root.FindResource(key)).Color;

                Assert.Equal("Crash report - Systema", fatal.Title);
                Assert.Equal(WindowStyle.SingleBorderWindow, fatal.WindowStyle);
                Assert.Contains("Systema ran into a problem and needs to close", texts);
                Assert.Contains("InvalidOperationException: Sequence contains no elements", texts);
                Assert.Contains(ReportPath, texts);
                Assert.Contains("Inner Exception (1)", fatal.StackTraceText.Text);
                Assert.Equal("Close Systema", fatal.CloseButton.Content);
                Assert.Equal("\uEB90", fatal.HeaderIcon.Text);
                Assert.Equal(Theme("AccentRedBrush"),       ((SolidColorBrush)fatal.HeaderIcon.Foreground).Color);
                Assert.Equal(Theme("CriticalBackgroundBrush"), ((SolidColorBrush)fatal.ErrorBar.Background).Color);
                Assert.Equal(Theme("BgPrimaryBrush"),       ((SolidColorBrush)fatal.Background).Color);

                // Survived: says Systema is still running, where it happened, "Dismiss"
                var error = CrashReportWindow.Build(SampleException(), "Memory — Load Error", ReportPath, RecentLog, fatal: false);
                Host(error);
                Assert.Equal("Error report - Systema", error.Title);
                Assert.Equal("Something went wrong", error.HeadingText.Text);
                Assert.StartsWith("Systema is still running.", error.SubtitleText.Text);
                Assert.StartsWith("Memory, Load Error  ·  Systema v", error.SystemInfoText.Text);
                Assert.Equal("Dismiss", error.CloseButton.Content);

                // Previous session: a warning (yellow), its report where the stack trace goes
                var previous = CrashReportWindow.BuildPreviousCrash(PreviousReport, RecentLog, ReportPath);
                Host(previous);
                Assert.Equal("Systema closed unexpectedly last time", previous.HeadingText.Text);
                Assert.Equal("Report", previous.StackTraceLabel.Text);
                Assert.Equal(PreviousReport, previous.StackTraceText.Text);
                Assert.Equal("Dismiss", previous.CloseButton.Content);
                Assert.Equal("\uE7BA", previous.HeaderIcon.Text);
                Assert.Equal(Theme("AccentYellowBrush"),   ((SolidColorBrush)previous.HeaderIcon.Foreground).Color);
                Assert.Equal(Theme("CautionBackgroundBrush"), ((SolidColorBrush)previous.ErrorBar.Background).Color);
            }

            if (PageRender.PreviewDir is not { } dir) return;
            foreach (var (palette, suffix) in new[] { ("Palette.Dark.xaml", "dark"), ("Palette.Light.xaml", "light") })
            {
                PageRender.UseTheme(palette);
                var fatal = Host(CrashReportWindow.Build(SampleException(), "Dispatcher Unhandled Exception", ReportPath, RecentLog, fatal: true));
                PageRender.SavePng((FrameworkElement)fatal.Child, Path.Combine(dir, $"crash-report-{suffix}.png"));
                var previous = Host(CrashReportWindow.BuildPreviousCrash(PreviousReport, RecentLog, ReportPath));
                PageRender.SavePng((FrameworkElement)previous.Child, Path.Combine(dir, $"crash-previous-{suffix}.png"));
            }
        });
    }
}
