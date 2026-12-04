// ════════════════════════════════════════════════════════════════════════════
// CrashReportWindow.xaml.cs  ·  Crash and error reports, in a standard Windows window
// ════════════════════════════════════════════════════════════════════════════
//
// Three kinds, one window:
//   ShowCrash          fatal. Closing it closes Systema, whichever way it is closed (its button,
//                      Windows' X, Alt+F4, Esc), so Systema never keeps running broken.
//   ShowError          a problem Systema survived. Closing it just dismisses it.
//   ShowPreviousCrash  the last session ended mid-operation (CrashGuard's sentinel). A warning,
//                      not an error: Systema is running fine now.
// The Build* factories only build the window, with no logging and no files, so tests can render
// them; the Show* methods also log, save the report, and show it.
// ════════════════════════════════════════════════════════════════════════════

using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Systema.Core;
using Systema.Services;

namespace Systema.Views;

public partial class CrashReportWindow : Window
{
    private const string CopiedText = "Copied";

    private string? _crashFilePath;
    private string _fullReport = string.Empty;
    private bool _isFatal = true;

    public CrashReportWindow()
    {
        InitializeComponent();
        ThemeManager.FollowTheme(this);   // title bar light or dark with Windows

        // Windows' own title bar means the X and Alt+F4 close the window without the Close
        // button, so the fatal shutdown happens here, on every way out.
        Closed += (_, _) =>
        {
            if (_isFatal) Application.Current?.Shutdown(1);
        };
    }

    /// <summary>
    /// Show the crash window for a fatal unhandled exception. Closing shuts down the app.
    /// </summary>
    public static void ShowCrash(Exception? ex, string context = "Unhandled Exception")
    {
        try
        {
            var logger = LoggerService.Instance;
            logger.Fatal("CrashHandler", $"[{context}] {ex?.GetType().Name}: {ex?.Message}", ex);

            var crashFile = logger.SaveCrashReport(ex, context);
            Build(ex, context, crashFile, logger.GetRecentLog(30), fatal: true).ShowDialog();
        }
        catch
        {
            MessageBox.Show(
                $"Systema ran into a problem and could not show the crash report.\n\n{ex?.Message}",
                "Systema",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    /// <summary>
    /// Show a crash report from a PREVIOUS session that was recovered on startup.
    /// Non-fatal: the app continues running after the user dismisses it.
    /// </summary>
    public static void ShowPreviousCrash(string report)
    {
        try
        {
            BuildPreviousCrash(report, LoggerService.Instance.GetRecentLog(30), CrashGuard.CrashReportPath).ShowDialog();
        }
        catch
        {
            MessageBox.Show(
                $"Systema closed unexpectedly last time.\n\n{report}",
                "Systema",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    /// <summary>
    /// Show the error window for a non-fatal error in any area. Closing just dismisses it; the app keeps running.
    /// </summary>
    public static void ShowError(Exception? ex, string context)
    {
        try
        {
            var logger = LoggerService.Instance;
            logger.Error("ErrorHandler", $"[{context}] {ex?.GetType().Name}: {ex?.Message}", ex);

            var crashFile = logger.SaveCrashReport(ex, context);
            Build(ex, context, crashFile, logger.GetRecentLog(30), fatal: false).ShowDialog();
        }
        catch
        {
            MessageBox.Show(
                $"Something went wrong in {context}.\n\n{ex?.Message}",
                "Systema",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    // ── Building the window (no logging, no files) ──────────────────────────

    /// <summary>The report for an exception: fatal (closing it closes Systema) or one Systema survived.</summary>
    internal static CrashReportWindow Build(Exception? ex, string context, string crashFilePath, string recentLog, bool fatal)
    {
        var win = new CrashReportWindow { _isFatal = fatal };
        win.Populate(ex, context, crashFilePath, recentLog);
        return win;
    }

    /// <summary>The report CrashGuard kept from a session that ended in the middle of something.</summary>
    internal static CrashReportWindow BuildPreviousCrash(string report, string recentLog, string reportPath)
    {
        var win = new CrashReportWindow { _isFatal = false };
        win._fullReport    = report;
        win._crashFilePath = reportPath;

        // A warning, not an error: Systema is running fine now.
        win.HeaderIcon.Text = "";
        win.HeaderIcon.SetResourceReference(TextBlock.ForegroundProperty, "AccentYellowBrush");
        win.ErrorBar.SetResourceReference(Border.BackgroundProperty, "CautionBackgroundBrush");

        win.HeadingText.Text      = "Systema closed unexpectedly last time";
        win.SubtitleText.Text     = "Its report was saved. To help get it fixed, copy the report and paste it in our Discord.";
        win.ErrorMessageText.Text = "The last session ended while Systema was in the middle of something. There are no error details, but the report shows what it was doing.";
        win.SystemInfoText.Text   = $"Systema v{AppVersion()}  ·  {GetWindowsVersionString()}  ·  {DateTime.Now:yyyy-MM-dd HH:mm:ss}";
        win.StackTraceLabel.Text  = "Report";
        win.StackTraceText.Text   = report;
        win.LogText.Text          = string.IsNullOrWhiteSpace(recentLog) ? "No log entries yet." : recentLog;
        win.CrashPathText.Text    = reportPath;
        win.CrashPathText.ToolTip = reportPath;
        win.CloseButton.Content   = "Dismiss";
        return win;
    }

    private void Populate(Exception? ex, string context, string crashFilePath, string recentLog)
    {
        _crashFilePath = crashFilePath;

        var appVersion = AppVersion();
        var osInfo     = GetWindowsVersionString();
        var timestamp  = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");

        // Systema survived this one: say so, and closing just dismisses it. (The fatal wording is
        // the XAML's.)
        if (!_isFatal)
        {
            Title               = "Error report - Systema";
            HeadingText.Text    = "Something went wrong";
            SubtitleText.Text   = "Systema is still running. To help get it fixed, copy the report and paste it in our Discord.";
            CloseButton.Content = "Dismiss";
        }

        ErrorMessageText.Text = ex != null
            ? $"{ex.GetType().Name}: {ex.Message}"
            : "Systema stopped unexpectedly, with no error details.";

        // Where it happened leads the details line for a survived error, as the subtitle used to say.
        SystemInfoText.Text = _isFatal
            ? $"Systema v{appVersion}  ·  {osInfo}  ·  {timestamp}"
            : $"{Place(context)}  ·  Systema v{appVersion}  ·  {osInfo}  ·  {timestamp}";

        StackTraceText.Text = ex != null
            ? BuildStackTrace(ex)
            : "No stack trace was recorded.";

        LogText.Text = string.IsNullOrWhiteSpace(recentLog)
            ? "No log entries yet."
            : recentLog;

        CrashPathText.Text    = crashFilePath;
        CrashPathText.ToolTip = crashFilePath;

        // Pre-build the clipboard report
        _fullReport = BuildFullReport(ex, context, crashFilePath, recentLog, osInfo, appVersion, timestamp);

        // Auto-scroll recent activity log to bottom
        Loaded += (_, _) =>
        {
            if (LogText.Parent is ScrollViewer sv)
                sv.ScrollToEnd();
        };
    }

    // ── Helpers ─────────────────────────────────────────────────────────────

    private static string AppVersion() =>
        Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "?";

    /// <summary>Where a survived error happened, readable: "Memory — Load Error" shows as "Memory, Load Error".</summary>
    internal static string Place(string context) => context.Replace(" — ", ", ");

    private static string BuildStackTrace(Exception ex)
    {
        var sb = new StringBuilder();
        var current = ex;
        int depth = 0;

        while (current != null)
        {
            if (depth > 0)
            {
                sb.AppendLine();
                sb.AppendLine($"─── Inner Exception ({depth}) ───");
                sb.AppendLine();
            }

            sb.AppendLine($"{current.GetType().FullName}: {current.Message}");

            if (!string.IsNullOrEmpty(current.StackTrace))
                sb.AppendLine(current.StackTrace);

            current = current.InnerException;
            depth++;
        }

        return sb.ToString().TrimEnd();
    }

    // Read as it is, ProductName says "Windows 10" on Windows 11 (Core/WindowsVersion.cs).
    private static string GetWindowsVersionString() => WindowsVersion.Describe();

    private static string BuildFullReport(
        Exception? ex, string context, string crashFilePath,
        string recentLog, string osInfo, string appVersion, string timestamp)
    {
        var sb = new StringBuilder();
        sb.AppendLine("╔══════════════════════════════════════════════════════════════╗");
        sb.AppendLine($"║           SYSTEMA CRASH REPORT v{appVersion,-26}  ║");
        sb.AppendLine("╚══════════════════════════════════════════════════════════════╝");
        sb.AppendLine();
        sb.AppendLine($"Time:        {timestamp}");
        sb.AppendLine($"Version:     Systema v{appVersion}");
        sb.AppendLine($"Context:     {context}");
        sb.AppendLine($"OS:          {osInfo}");
        sb.AppendLine($"Runtime:     .NET {Environment.Version}");
        sb.AppendLine($"CPU Cores:   {Environment.ProcessorCount}");
        sb.AppendLine($"Working Set: {Environment.WorkingSet / 1024 / 1024} MB (process)");
        sb.AppendLine($"64-bit OS:   {Environment.Is64BitOperatingSystem}");
        sb.AppendLine($"Machine:     {Environment.MachineName}");
        sb.AppendLine();

        // Extra runtime diagnostics
        try
        {
            var gcInfo = GC.GetGCMemoryInfo();
            sb.AppendLine($"GC Total RAM:    {gcInfo.TotalAvailableMemoryBytes / 1024 / 1024} MB");
            sb.AppendLine($"GC Committed:    {gcInfo.TotalCommittedBytes / 1024 / 1024} MB");
        }
        catch { }

        try
        {
            var drive = new System.IO.DriveInfo("C");
            if (drive.IsReady)
                sb.AppendLine($"Disk C:          {drive.AvailableFreeSpace / 1024 / 1024 / 1024} GB free / {drive.TotalSize / 1024 / 1024 / 1024} GB total");
        }
        catch { }

        try
        {
            sb.AppendLine($"Process Count:   {System.Diagnostics.Process.GetProcesses().Length}");
        }
        catch { }

        sb.AppendLine();
        sb.AppendLine("══════════════════ ERROR ══════════════════════════════════════");
        sb.AppendLine(ex != null ? $"{ex.GetType().FullName}: {ex.Message}" : "(No exception)");
        if (ex?.InnerException != null)
            sb.AppendLine($"  Inner: {ex.InnerException.GetType().FullName}: {ex.InnerException.Message}");
        sb.AppendLine();
        sb.AppendLine("══════════════════ STACK TRACE ════════════════════════════════");
        sb.AppendLine(ex != null ? BuildStackTrace(ex) : "(No stack trace)");
        sb.AppendLine();
        sb.AppendLine("══════════════════ RECENT ACTIVITY ════════════════════════════");
        sb.AppendLine(string.IsNullOrWhiteSpace(recentLog) ? "(No log entries)" : recentLog);
        sb.AppendLine();
        sb.AppendLine("══════════════════════════════════════════════════════════════");
        sb.AppendLine($"Report file: {crashFilePath}");
        sb.AppendLine("Please paste this report in the Systema Discord: https://discord.gg/yYhM7mdupH");
        sb.AppendLine("══════════════════════════════════════════════════════════════");
        return sb.ToString();
    }

    // ── Event Handlers ───────────────────────────────────────────────────────

    private void CopyReport_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (string.IsNullOrEmpty(_fullReport)) return;

            System.Windows.Clipboard.SetText(_fullReport);
            if (sender is System.Windows.Controls.Button btn) ShowCopied(btn);
        }
        catch { }
    }

    // The button says "Copied" for 2 seconds, in its own colours: a plain word, the way Windows
    // confirms a copy. A second click while it says so changes nothing, so it always comes back.
    private static void ShowCopied(System.Windows.Controls.Button btn)
    {
        if (Equals(btn.Content, CopiedText)) return;

        var original = btn.Content;
        btn.Content = CopiedText;

        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        timer.Tick += (_, _) => { btn.Content = original; timer.Stop(); };
        timer.Start();
    }

    private void OpenLogsFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var folder = Path.GetDirectoryName(_crashFilePath);
            if (!string.IsNullOrEmpty(folder) && Directory.Exists(folder))
                Process.Start("explorer.exe", folder);
        }
        catch { }
    }

    private void Discord_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("https://discord.gg/yYhM7mdupH")
            {
                UseShellExecute = true
            });
        }
        catch { }
    }

    // A fatal report shuts Systema down in its Closed handler (see the constructor).
    private void Close_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }
}
