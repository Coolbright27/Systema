// ════════════════════════════════════════════════════════════════════════════
// DiagnosticsReportWindow.xaml.cs  ·  The activity log, in a standard Windows window
// ════════════════════════════════════════════════════════════════════════════
//
// Windows' own title bar, kept light or dark with the theme (ThemeManager.FollowTheme), and the
// app's palette, like the other dialogs. Each level shows an icon plus its name, coloured from
// the theme. "Show" picks the levels listed; the search box narrows them further.
// ════════════════════════════════════════════════════════════════════════════

using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Button = System.Windows.Controls.Button;
using Systema.Services;

namespace Systema.Views;

public partial class DiagnosticsReportWindow : Window
{
    private const string CopiedText = "Copied";

    private readonly DispatcherTimer _refreshTimer;
    private LogLevel?  _currentFilter; // null = everything
    private string     _searchText    = string.Empty;

    // The rows shown, kept between refreshes (ShowEntries), and the "Show" and search they're for.
    private readonly ObservableCollection<LogEntry> _rows = new();
    private (LogLevel? Show, string? Search) _rowsFor;

    public DiagnosticsReportWindow()
    {
        InitializeComponent();
        Systema.Core.ThemeManager.FollowTheme(this);   // title bar light or dark with Windows
        LogListBox.ItemsSource = _rows;

        _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _refreshTimer.Tick += (_, _) => RefreshLog();

        Loaded += OnLoaded;
        Closed += OnClosed;
    }

    /// <summary>Opens the activity log as a dialog.</summary>
    public static new void Show()
    {
        try
        {
            var win = new DiagnosticsReportWindow();
            win.ShowDialog();
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                $"Could not open the activity log.\n\n{ex.Message}",
                "Systema",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    // ── Lifecycle ─────────────────────────────────────────────────────────────

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        RefreshLog();
        _refreshTimer.Start();
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _refreshTimer.Stop();
    }

    // ── Log refresh ───────────────────────────────────────────────────────────

    private void RefreshLog()
    {
        try
        {
            ShowEntries(LoggerService.Instance.RecentEntries);
        }
        catch { /* never crash the UI refresh */ }
    }

    /// <summary>
    /// Lists these entries for the current "Show" choice and search. The rows are kept, not
    /// replaced: a refresh adds only the new entries and drops the ones the log no longer keeps, so
    /// a selected row stays selected and scrolling up to read stays put. It follows the newest
    /// entries only while you're already at the bottom. (Every refresh used to rebuild the list and
    /// jump to the bottom, so nothing above it could be read for more than 2 seconds.)
    /// </summary>
    internal void ShowEntries(IReadOnlyCollection<LogEntry> all)
    {
        var list = Shown(all, _currentFilter, _searchText);
        var scroller = ListScroller();
        bool follow = scroller == null || scroller.VerticalOffset >= scroller.ScrollableHeight - 0.5;

        int? dropped = _rowsFor == (_currentFilter, _searchText) ? UpdateRows(_rows, list) : null;
        if (dropped == null)
        {
            // A different "Show" or search, or the log moved past everything shown: start over.
            _rows.Clear();
            foreach (var entry in list) _rows.Add(entry);
            _rowsFor = (_currentFilter, _searchText);
            follow = true;
        }
        else if (dropped > 0 && !follow && scroller != null)
        {
            // Rows left the top: keep what you're reading where it was.
            scroller.ScrollToVerticalOffset(Math.Max(0, scroller.VerticalOffset - dropped.Value));
        }

        CountText.Text      = _rows.Count == 1 ? "1 entry" : $"{_rows.Count} entries";
        ErrorCountText.Text = Problems(all);

        if (follow && _rows.Count > 0)
            LogListBox.ScrollIntoView(_rows[^1]);
    }

    /// <summary>
    /// Brings the shown rows up to date with the latest entries (same "Show" and search) without
    /// replacing the ones still there: drops what left the front of the log, adds what's new. The
    /// log keeps the same entry objects, so they're matched by reference. Returns how many rows
    /// were dropped, or null when the two can't be lined up and the list has to start over.
    /// </summary>
    internal static int? UpdateRows(IList<LogEntry> rows, IReadOnlyList<LogEntry> latest)
    {
        if (rows.Count == 0) return null;

        // The newest row shown, found in the latest entries (newest first: it's near the end).
        int last = -1;
        for (int i = latest.Count - 1; i >= 0; i--)
            if (ReferenceEquals(latest[i], rows[^1])) { last = i; break; }
        if (last < 0) return null;

        // Everything up to it must be the same rows, minus the ones gone from the front.
        int drop = rows.Count - (last + 1);
        if (drop < 0) return null;
        for (int i = 0; i <= last; i++)
            if (!ReferenceEquals(rows[drop + i], latest[i])) return null;

        for (int i = 0; i < drop; i++) rows.RemoveAt(0);
        for (int i = last + 1; i < latest.Count; i++) rows.Add(latest[i]);
        return drop;
    }

    /// <summary>The list's own scroll viewer (the first one inside it), once it has one.</summary>
    private ScrollViewer? ListScroller()
    {
        var queue = new Queue<DependencyObject>();
        queue.Enqueue(LogListBox);
        while (queue.Count > 0)
        {
            var node = queue.Dequeue();
            if (node is ScrollViewer sv) return sv;
            int n = System.Windows.Media.VisualTreeHelper.GetChildrenCount(node);
            for (int i = 0; i < n; i++) queue.Enqueue(System.Windows.Media.VisualTreeHelper.GetChild(node, i));
        }
        return null;
    }

    /// <summary>The entries a "Show" choice (null = everything) and search text leave in the list.</summary>
    internal static List<LogEntry> Shown(IReadOnlyCollection<LogEntry> all, LogLevel? show, string search)
    {
        // Filter by level. Errors include fatal errors (crashes), which it used to leave out.
        IEnumerable<LogEntry> filtered = show switch
        {
            LogLevel.Error => all.Where(e => e.Level >= LogLevel.Error),
            { } level      => all.Where(e => e.Level == level),
            null           => all,
        };

        // Filter by search text
        if (!string.IsNullOrWhiteSpace(search))
        {
            filtered = filtered.Where(e =>
                e.Message.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                e.Source.Contains(search,  StringComparison.OrdinalIgnoreCase) ||
                e.Level.ToString().Contains(search, StringComparison.OrdinalIgnoreCase));
        }

        return filtered.ToList();
    }

    /// <summary>
    /// Problems at a glance, over everything kept whatever "Show" is on: "2 errors, 5 warnings",
    /// or nothing. Most problems are logged as warnings, and the badge used to count only errors.
    /// </summary>
    internal static string Problems(IReadOnlyCollection<LogEntry> all)
    {
        int errorCount = all.Count(e => e.Level >= LogLevel.Error);
        int warnCount  = all.Count(e => e.Level == LogLevel.Warning);
        var problems   = new List<string>();
        if (errorCount > 0) problems.Add($"{errorCount} error{(errorCount == 1 ? "" : "s")}");
        if (warnCount  > 0) problems.Add($"{warnCount} warning{(warnCount == 1 ? "" : "s")}");
        return string.Join(", ", problems);
    }

    // ── Show and search ───────────────────────────────────────────────────────

    // "Show" picks the levels listed. The XAML selects "Everything" while the window is still
    // being built, so the list is only refreshed once it has loaded (OnLoaded fills it).
    private void Filter_Changed(object sender, SelectionChangedEventArgs e)
    {
        var picked = (sender as System.Windows.Controls.ComboBox)?.SelectedItem as System.Windows.Controls.ComboBoxItem;
        _currentFilter = (picked?.Tag as string) switch
        {
            "Info"    => (LogLevel?)LogLevel.Info,
            "Warning" => (LogLevel?)LogLevel.Warning,
            "Error"   => (LogLevel?)LogLevel.Error,
            _         => null
        };

        if (IsLoaded) RefreshLog();
    }

    private void Search_Changed(object sender, TextChangedEventArgs e)
    {
        _searchText = SearchBox.Text;
        SearchHint.Visibility = _searchText.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (IsLoaded) RefreshLog();
    }

    private void OpenLogFile_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var path = LoggerService.Instance.LogFilePath;
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Could not open the log file.\n\n{ex.Message}", "Systema",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    // ── Buttons ───────────────────────────────────────────────────────────────

    private void CopyReport_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            // Build tab-separated text of whatever is currently shown
            if (LogListBox.ItemsSource is not IEnumerable<LogEntry> entries) return;

            var sb = new StringBuilder();
            sb.AppendLine($"Systema Activity Log — {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            sb.AppendLine(new string('─', 80));

            foreach (var entry in entries)
            {
                sb.AppendLine(
                    $"{entry.Timestamp:HH:mm:ss.fff}  {entry.Level,-7}  [{entry.Source}]  {entry.Message}");
                if (!string.IsNullOrEmpty(entry.StackTrace))
                {
                    sb.AppendLine($"  Stack: {entry.StackTrace}");
                }
            }

            System.Windows.Clipboard.SetText(sb.ToString());
            if (sender is Button btn) ShowCopied(btn);
        }
        catch { /* clipboard can fail silently */ }
    }

    private void CopyFullReport_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            // How much it holds is Core/LogRules.cs: the last 800 lines, 25 errors and 50 warnings.
            var report = LoggerService.Instance.GetDiagnosticsReport();
            System.Windows.Clipboard.SetText(report);
            if (sender is Button btn) ShowCopied(btn);
        }
        catch { /* clipboard can fail silently */ }
    }

    // The button says "Copied" for 2 seconds, in its own colours: a plain word, the way Windows
    // confirms a copy. A second click while it says so changes nothing, so it always comes back.
    private static void ShowCopied(Button btn)
    {
        if (Equals(btn.Content, CopiedText)) return;

        var original = btn.Content;
        btn.Content = CopiedText;

        var flash = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        flash.Tick += (_, _) =>
        {
            btn.Content = original;
            flash.Stop();
        };
        flash.Start();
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

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }
}
