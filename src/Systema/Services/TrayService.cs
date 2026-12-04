// ════════════════════════════════════════════════════════════════════════════
// TrayService.cs  ·  System tray icon and Ghost Mode (background throttle)
// ════════════════════════════════════════════════════════════════════════════
//
// Creates and manages a WinForms NotifyIcon for the system tray. When the main
// window is hidden, Ghost Mode lowers the app's own process priority and trims
// its working set via P/Invoke to minimise resource impact while running in the
// background. Ghost Mode is cancelled when the window is shown again.
//
// RELATED FILES
//   App.xaml.cs          — creates TrayService and passes window visibility events
//   GameBoosterService.cs — may also signal Ghost Mode during active game boost
// ════════════════════════════════════════════════════════════════════════════

using System.Drawing;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;


namespace Systema.Services;

/// <summary>
/// Manages the system-tray NotifyIcon and Ghost Mode (low-priority idle state).
/// Ghost Mode: working set trimmed; Idle priority unless the Systema Engine is running
/// (Core.OwnProcessPriority decides).
/// </summary>
public sealed class TrayService : IDisposable
{
    // ── P/Invoke ───────────────────────────────────────────────────────────────
    // Priority itself is set by Core.OwnProcessPriority, the one owner of Systema's own class.

    // EmptyWorkingSet lives in psapi.dll (not kernel32.dll).
    // On Windows 8+ kernel32 re-exports it as K32EmptyWorkingSet, but the
    // undecorated name is only guaranteed in psapi.dll across all Win10 builds.
    [DllImport("psapi.dll", SetLastError = true)]
    private static extern bool EmptyWorkingSet(IntPtr hProcess);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    // ── State ──────────────────────────────────────────────────────────────────
    private readonly NotifyIcon _notifyIcon;
    private static readonly LoggerService _log = LoggerService.Instance;

    private bool _isGhostMode;
    public bool IsGhostMode => _isGhostMode;

    // The "Toggle Game Boost" menu item — kept as a field so its caption and
    // checkmark can be refreshed by UpdateBoostMenuState() when the boost state
    // changes (whether triggered from the tray, the UI, or game auto-detection).
    private ToolStripMenuItem? _boostItem;

    /// <summary>Fired when the user requests to show the main window from the tray menu.</summary>
    public event Action? ShowWindowRequested;

    /// <summary>Fired when the user requests to exit from the tray menu.</summary>
    public event Action? ExitRequested;

    /// <summary>
    /// Fired when the user clicks "Toggle Game Boost" in the tray menu.
    /// App.xaml.cs wires this to GameBoosterService.Enable/DisableManualBoostAsync.
    /// </summary>
    public event Action? ToggleBoostRequested;

    /// <summary>Fired when the user toggles the Task Sleep engine from the tray menu.</summary>
    public event Action? ToggleTaskSleepRequested;

    /// <summary>Fired when the user picks "Check for updates" from the tray menu.</summary>
    public event Action? CheckForUpdatesRequested;

    /// <summary>Fired with "balanced" / "performance" from the Power plan submenu.</summary>
    public event Action<string>? PowerPlanRequested;

    /// <summary>
    /// Fired just before the menu is shown, so the caller can refresh the toggle states.
    /// Doing it here rather than on a timer means no background work for a menu nobody has opened.
    /// </summary>
    public event Action? MenuOpening;

    // Task Sleep item — caption/checkmark refreshed by UpdateTaskSleepMenuState().
    private ToolStripMenuItem? _sleepItem;

    // Power plan items — the current plan is ticked by UpdatePowerPlanMenuState().
    private ToolStripMenuItem? _balancedItem;
    private ToolStripMenuItem? _bestPerformanceItem;

    // ── Windows 11 menu theming ────────────────────────────────────────────────
    // The tray menu is WinForms, which on its own draws the square, light Windows 7 style.
    // To read like Windows 11's own dark menus (and the rest of the app): the Win11 flyout
    // palette, a rounded hover highlight inset from the edges, roomier rows, and DWM rounded
    // corners with DWM's own border and shadow (see RoundCorners).
    //
    // The colour table still matters: the stock one paints a light IMAGE MARGIN gutter down
    // the left edge, which gives the game away even after the background is darkened.
    // Windows 11 flyout colours for the current theme (ThemeManager follows Windows light/dark).
    private static bool Light => Systema.Core.ThemeManager.IsLight;
    private static System.Drawing.Color Rgb(byte r, byte g, byte b) => System.Drawing.Color.FromArgb(r, g, b);
    private static System.Drawing.Color MenuBack    => Light ? Rgb(0xF9, 0xF9, 0xF9) : Rgb(0x2C, 0x2C, 0x2C);   // PopupBrush
    private static System.Drawing.Color MenuText    => Light ? Rgb(0x1B, 0x1B, 0x1B) : Rgb(0xFF, 0xFF, 0xFF);
    private static System.Drawing.Color MenuTextDim => Light ? Rgb(0x86, 0x86, 0x86) : Rgb(0x9A, 0x9A, 0x9A);
    private static System.Drawing.Color MenuHover   => Light ? Rgb(0xEC, 0xEC, 0xEC) : Rgb(0x38, 0x38, 0x38);
    private static System.Drawing.Color MenuLine    => Light ? Rgb(0xE0, 0xE0, 0xE0) : Rgb(0x3D, 0x3D, 0x3D);
    private static int MenuBorderColorRef           => Light ? 0x00E0E0E0 : 0x003A3A3A;   // COLORREF, PopupStrokeBrush
    private static System.Drawing.Color MenuAccent
    {
        get { var a = Systema.Core.ThemeManager.Accent; return Rgb(a.R, a.G, a.B); }
    }
    private static readonly System.Drawing.Font  MenuFont = new("Segoe UI", 9f);

    private sealed class SystemaMenuColors : ProfessionalColorTable
    {

        public override System.Drawing.Color ToolStripDropDownBackground        => MenuBack;
        public override System.Drawing.Color MenuBorder                         => MenuBack;
        public override System.Drawing.Color ToolStripBorder                    => MenuBack;
        // Kill the light left gutter.
        public override System.Drawing.Color ImageMarginGradientBegin           => MenuBack;
        public override System.Drawing.Color ImageMarginGradientMiddle          => MenuBack;
        public override System.Drawing.Color ImageMarginGradientEnd             => MenuBack;
        public override System.Drawing.Color ImageMarginRevealedGradientBegin   => MenuBack;
        public override System.Drawing.Color ImageMarginRevealedGradientMiddle  => MenuBack;
        public override System.Drawing.Color ImageMarginRevealedGradientEnd     => MenuBack;
        public override System.Drawing.Color SeparatorDark                      => MenuLine;
        public override System.Drawing.Color SeparatorLight                     => MenuLine;
    }

    private sealed class SystemaMenuRenderer : ToolStripProfessionalRenderer
    {

        public SystemaMenuRenderer() : base(new SystemaMenuColors()) { RoundedEdges = false; }

        // DWM draws the border (rounded) on Windows 11; a square WinForms one would poke out
        // past the rounded corners.
        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e) { }

        // Windows 11 highlight: a 4px-rounded pill inset from the menu's edges, not a full-width bar.
        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            if (!e.Item.Enabled || !(e.Item.Selected || e.Item.Pressed)) return;
            var r = new Rectangle(4, 1, e.Item.Width - 8, e.Item.Height - 2);
            e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using var path = RoundedRect(r, 4);
            using var brush = new SolidBrush(MenuHover);
            e.Graphics.FillPath(brush, path);
        }

        private static System.Drawing.Drawing2D.GraphicsPath RoundedRect(Rectangle r, int radius)
        {
            int d = radius * 2;
            var p = new System.Drawing.Drawing2D.GraphicsPath();
            p.AddArc(r.Left, r.Top, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Top, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            // Disabled items (Exit stays enabled; this covers any future dimmed entry) and
            // the right-aligned status hints both read as secondary text.
            e.TextColor = e.Item.Enabled ? MenuText : MenuTextDim;
            base.OnRenderItemText(e);
        }

        protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
        {
            e.ArrowColor = MenuTextDim;          // submenu chevron
            base.OnRenderArrow(e);
        }

        protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
        {
            // Tint the checkmark to the single accent instead of the system blue.
            using var pen = new Pen(MenuAccent, 1.8f);
            var r = e.ImageRectangle;
            int cx = r.Left + r.Width / 2, cy = r.Top + r.Height / 2;
            e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            e.Graphics.DrawLines(pen, new[]
            {
                new PointF(cx - 4f, cy),
                new PointF(cx - 1f, cy + 3.2f),
                new PointF(cx + 4.5f, cy - 3.6f),
            });
        }
    }

    // ── Constructor ────────────────────────────────────────────────────────────
    public TrayService()
    {
        _notifyIcon = new NotifyIcon
        {
            Text    = "Systema",
            Visible = true,
            Icon    = LoadIcon()
        };

        _notifyIcon.DoubleClick += (_, _) => ShowWindowRequested?.Invoke();
        _notifyIcon.ContextMenuStrip = BuildContextMenu();

        StartVisibilityReassert();
    }

    // When Systema launches at boot it can beat explorer's taskbar to the punch, so the icon's
    // initial add silently fails. WinForms re-adds on the TaskbarCreated broadcast, but if the
    // shell was already up (just not tray-ready yet) that broadcast never comes and the icon stays
    // missing — which locks a tray-only app out of view. Re-asserting the icon a few times over the
    // first ~20 s forces a re-add once the tray is ready. Each toggle is a brief no-op flicker if the
    // icon is already present.
    private System.Windows.Forms.Timer? _reassertTimer;
    private int _reassertTicks;

    private void StartVisibilityReassert()
    {
        _reassertTimer = new System.Windows.Forms.Timer { Interval = 5000 };
        _reassertTimer.Tick += (_, _) =>
        {
            try { _notifyIcon.Visible = false; _notifyIcon.Visible = true; } catch { /* non-critical */ }
            if (++_reassertTicks >= 4)
            {
                _reassertTimer?.Stop();
                _reassertTimer?.Dispose();
                _reassertTimer = null;
            }
        };
        _reassertTimer.Start();
    }

    // ── Public API ─────────────────────────────────────────────────────────────

    /// <summary>
    /// Enter Ghost Mode: trim RAM and step out of the way. Idle priority when the Systema Engine
    /// is off; Normal while it runs, since it has to react to the apps it manages (see
    /// <see cref="Core.OwnProcessPriority"/>, which owns the policy).
    /// </summary>
    public void EnterGhostMode()
    {
        if (_isGhostMode) return;
        _isGhostMode = true;

        try
        {
            Core.OwnProcessPriority.SetHidden(true);
            EmptyWorkingSet(GetCurrentProcess());
            _log.Info("TrayService", Core.OwnProcessPriority.IsIdle
                ? "Ghost Mode activated (Idle priority, working set trimmed)"
                : "Ghost Mode activated (working set trimmed; Normal priority kept while the Systema Engine runs)");
        }
        catch (Exception ex)
        {
            _log.Warn("TrayService", "Failed to enter Ghost Mode fully", ex);
        }
    }

    /// <summary>Exit Ghost Mode: restore Normal CPU priority.</summary>
    public void ExitGhostMode()
    {
        if (!_isGhostMode) return;
        _isGhostMode = false;

        try
        {
            Core.OwnProcessPriority.SetHidden(false);
            _log.Info("TrayService", "Ghost Mode deactivated (Normal priority restored)");
        }
        catch (Exception ex)
        {
            _log.Warn("TrayService", "Failed to restore Normal priority", ex);
        }
    }

    // ── Temporary priority borrow ─────────────────────────────────────────────
    // Ghost Mode parks the process at Idle when the engine is off, which is right for sitting in
    // the tray doing nothing and wrong for the one moment that matters: applying a game boost.
    // A boost fires exactly when the machine is busiest (a game is launching), so at Idle
    // priority its registry reads, power-plan switch and Dell BIOS WMI calls stretched from
    // well under a second to nine, and the UI heartbeat starved long enough for the crash
    // watchdog to file a false "UI THREAD FREEZE" report.
    //
    // Callers borrow Normal priority for the duration of that work and give it straight back.
    // Refcounted inside OwnProcessPriority, because an activate and a deactivate can overlap.

    /// <summary>
    /// Runs the caller at Normal priority even while Ghost Mode is active, until the returned
    /// handle is disposed. Returns null when the window is open (it is Normal already).
    /// </summary>
    public IDisposable? BorrowNormalPriority() =>
        _isGhostMode ? Core.OwnProcessPriority.Borrow() : null;

    /// <summary>Show a balloon tip notification from the tray icon.</summary>
    public void ShowBalloon(string title, string message, ToolTipIcon icon = ToolTipIcon.Info, int timeout = 4000)
    {
        try
        {
            _notifyIcon.ShowBalloonTip(timeout, title, message, icon);
        }
        catch { /* non-critical */ }
    }

    /// <summary>Update the tray icon tooltip text (e.g. when Game Boost is active).</summary>
    public void SetTooltip(string text)
    {
        // NotifyIcon.Text has a 63-char limit
        _notifyIcon.Text = text.Length > 63 ? text[..63] : text;
    }

    /// <summary>
    /// Refreshes the "Toggle Game Boost" tray menu item to reflect the current
    /// boost state. Call from App.xaml.cs on BoostActivated / BoostDeactivated so
    /// the menu caption + checkmark stay in sync no matter what triggered the
    /// change (tray click, in-app toggle, or game auto-detection).
    /// Safe to call from any thread — marshals onto the NotifyIcon's owning thread.
    /// </summary>
    public void UpdateBoostMenuState(bool boostActive)
    {
        if (_boostItem == null) return;
        void Apply()
        {
            _boostItem.Text    = boostActive ? "Stop Game Boost" : "Start Game Boost";
            _boostItem.Checked = boostActive;
        }
        // ContextMenuStrip is a WinForms control — touch it on its own thread.
        if (_notifyIcon.ContextMenuStrip is { } cms && cms.InvokeRequired)
            cms.BeginInvoke((Action)Apply);
        else
            Apply();
    }

    // ── Private helpers ────────────────────────────────────────────────────────

    private ContextMenuStrip BuildContextMenu()
    {
        var menu = new ContextMenuStrip
        {
            Renderer     = new SystemaMenuRenderer(),
            BackColor    = MenuBack,
            ForeColor    = MenuText,
            Font         = MenuFont,
            Padding      = new Padding(0, 4, 0, 4),
            ShowCheckMargin = false,   // the image margin already hosts the checkmark
            ShowImageMargin = true,    // keep it: without it, Checked items draw nothing
        };
        menu.HandleCreated += (_, _) => RoundCorners(menu);   // before first show: no square flash
        menu.Opened        += (_, _) => RoundCorners(menu);

        var openItem = new ToolStripMenuItem("Open Systema");
        // Create a bold font and track it explicitly — WinForms does not dispose fonts set on menu items,
        // so we hook the menu's Disposed event to release the GDI resource.
        var boldFont = new Font(MenuFont, System.Drawing.FontStyle.Bold);
        openItem.Font = boldFont;
        menu.Disposed += (_, _) => boldFont.Dispose();
        openItem.Click += (_, _) => ShowWindowRequested?.Invoke();

        // "Toggle Game Boost" — lets the user start/stop Game Boost without opening
        // the window. Caption + checkmark are refreshed by UpdateBoostMenuState().
        _boostItem = new ToolStripMenuItem("Start Game Boost");
        _boostItem.Click += (_, _) => ToggleBoostRequested?.Invoke();

        // Task Sleep engine. The napped count rides in ShortcutKeyDisplayString, which
        // WinForms right-aligns for free — no custom drawing needed for the status hint.
        _sleepItem = new ToolStripMenuItem("Task Sleep");
        _sleepItem.Click += (_, _) => ToggleTaskSleepRequested?.Invoke();

        var powerItem = new ToolStripMenuItem("Power plan");
        // Only the two plans PowerPlanService actually implements. "Best performance" is Windows 11's
        // own name for it: it's Ultimate Performance where Systema may use it, otherwise High
        // Performance (it used to say "High performance" either way). The current one is ticked.
        _balancedItem        = new ToolStripMenuItem("Balanced");
        _bestPerformanceItem = new ToolStripMenuItem("Best performance");
        _balancedItem.Click        += (_, _) => PowerPlanRequested?.Invoke("balanced");
        _bestPerformanceItem.Click += (_, _) => PowerPlanRequested?.Invoke("performance");
        powerItem.DropDownItems.Add(_balancedItem);
        powerItem.DropDownItems.Add(_bestPerformanceItem);
        // The submenu is its own ToolStrip, so it needs the renderer too or it opens light.
        powerItem.DropDown.Renderer  = new SystemaMenuRenderer();
        powerItem.DropDown.BackColor = MenuBack;
        powerItem.DropDown.ForeColor = MenuText;
        powerItem.DropDown.Font      = MenuFont;
        powerItem.DropDown.Padding   = new Padding(0, 4, 0, 4);
        powerItem.DropDown.HandleCreated += (_, _) => RoundCorners(powerItem.DropDown);
        powerItem.DropDown.Opened        += (_, _) => RoundCorners(powerItem.DropDown);

        var updateItem = new ToolStripMenuItem("Check for updates");
        updateItem.Click += (_, _) => CheckForUpdatesRequested?.Invoke();

        var exitItem = new ToolStripMenuItem("Exit Systema");
        exitItem.Click += (_, _) => ExitRequested?.Invoke();

        menu.Items.Add(openItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_boostItem);
        menu.Items.Add(_sleepItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(powerItem);
        menu.Items.Add(updateItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(exitItem);

        // Windows 11 rows are roomier than WinForms' default ~22px.
        foreach (ToolStripItem item in menu.Items)
            if (item is ToolStripMenuItem mi) mi.Padding = new Padding(0, 4, 0, 4);
        foreach (ToolStripItem item in powerItem.DropDownItems)
            item.Padding = new Padding(0, 4, 0, 4);

        // Follow Windows light/dark: re-check the theme (the main window may not exist yet to hear
        // a change) and repaint in the current colours each time the menu opens.
        menu.Opening += (_, _) =>
        {
            try { System.Windows.Application.Current?.Dispatcher.Invoke(Systema.Core.ThemeManager.Refresh); } catch { }
            foreach (var dd in new ToolStripDropDown[] { menu, powerItem.DropDown })
            {
                dd.BackColor = MenuBack;
                dd.ForeColor = MenuText;
            }
        };
        menu.Opening += (_, _) => MenuOpening?.Invoke();
        return menu;
    }

    // ── Windows 11 rounded menu corners ────────────────────────────────────────
    // The same DWM corner preference MainWindow uses. On a popup it also gets DWM's own thin
    // border and soft shadow, which is exactly how Windows 11 draws its native menus.
    // Best effort: on Windows 10 the calls fail and the menu stays square.
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWA_BORDER_COLOR             = 34;
    private const int DWMWCP_ROUND                   = 2;

    private static void RoundCorners(ToolStripDropDown dropDown)
    {
        try
        {
            if (!dropDown.IsHandleCreated) return;
            int round = DWMWCP_ROUND;
            DwmSetWindowAttribute(dropDown.Handle, DWMWA_WINDOW_CORNER_PREFERENCE, ref round, sizeof(int));
            int border = MenuBorderColorRef;   // COLORREF (0x00BBGGRR)
            DwmSetWindowAttribute(dropDown.Handle, DWMWA_BORDER_COLOR, ref border, sizeof(int));
        }
        catch { /* older Windows: square corners */ }
    }

    /// <summary>
    /// Refreshes the Task Sleep row (checkmark + right-aligned on/off hint).
    /// The engine exposes no live "napped count", so the hint states the engine state rather
    /// than inventing a number — a wrong count would be worse than no count.
    /// </summary>
    public void UpdateTaskSleepMenuState(bool engineOn)
    {
        if (_sleepItem == null) return;
        void Apply()
        {
            _sleepItem.Checked = engineOn;
            _sleepItem.ShortcutKeyDisplayString = engineOn ? "on" : "off";
        }
        if (_notifyIcon.ContextMenuStrip is { } cms && cms.InvokeRequired)
            cms.BeginInvoke((Action)Apply);
        else
            Apply();
    }

    /// <summary>
    /// Ticks the plan that's really active when the menu opens. Neither is ticked on another plan
    /// (Power saver, or a PC maker's own), which is what Windows' own lists do too. While Auto Pilot
    /// keeps the plan (<paramref name="locked"/>, Core/AutoPilotSwitchRules.cs), both are greyed out
    /// like Performance mode's switch: Auto Pilot would only switch it back.
    /// </summary>
    public void UpdatePowerPlanMenuState(bool balancedActive, bool bestPerformanceActive, bool locked)
    {
        if (_balancedItem == null || _bestPerformanceItem == null) return;
        void Apply()
        {
            _balancedItem.Checked        = balancedActive;
            _bestPerformanceItem.Checked = bestPerformanceActive;
            string? why = locked ? "Managed by Auto Pilot. Turn off Auto Pilot Mode to change it." : null;
            foreach (var item in new[] { _balancedItem, _bestPerformanceItem })
            {
                item.Enabled     = !locked;
                item.ToolTipText = why;
            }
        }
        if (_notifyIcon.ContextMenuStrip is { } cms && cms.InvokeRequired)
            cms.BeginInvoke((Action)Apply);
        else
            Apply();
    }

    private static Icon LoadIcon()
    {
        // Primary: the icon embedded in this assembly. It always matches the current build and has no
        // file-path dependency. (The single-file deployment doesn't place a loose logo.ico next to the
        // exe, and an old copy can linger in {app}\Assets — reading that file showed a stale tray icon.)
        try
        {
            var asm = Assembly.GetExecutingAssembly();
            var resName = Array.Find(asm.GetManifestResourceNames(),
                n => n.EndsWith("logo.ico", StringComparison.OrdinalIgnoreCase));
            if (resName != null)
            {
                using var s = asm.GetManifestResourceStream(resName);
                if (s != null) return new Icon(s, SystemInformation.SmallIconSize);
            }
        }
        catch { /* fall through to the on-disk copy */ }

        // Fallback: a logo.ico deployed next to the app.
        try
        {
            string iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "logo.ico");
            if (File.Exists(iconPath))
                return new Icon(iconPath);
        }
        catch { /* fall through to system icon */ }

        // Last resort: a standard system icon.
        return SystemIcons.Application;
    }

    public void Dispose()
    {
        try { _reassertTimer?.Stop(); _reassertTimer?.Dispose(); } catch { }
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
    }
}
