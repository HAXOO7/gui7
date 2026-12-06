using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Principal;
using System.Threading;
using System.Windows.Forms;
using System.Runtime.InteropServices;

[assembly: AssemblyTitle("鬼7")]
[assembly: AssemblyProduct("鬼7")]
[assembly: AssemblyDescription("让 Windows 桌面图标沿轨道循环移动")]
[assembly: AssemblyVersion("1.3.0.0")]
[assembly: AssemblyFileVersion("1.3.0.0")]

namespace DesktopOrbit
{
    // Win11 Mica / Acrylic backdrop via dwmapi.dll.
    // Win11: full effect.  Win10: silently degrades to semi-transparent.  Win7: no-op.
    // Only changes our own window's rendering; no registry / wallpaper / system change.
    // Window show/restore helpers for the tray.  Hiding a Sizable form that was
    // minimized (Hide()) leaves its client area collapsed, so Show() comes back
    // as a tiny gray box.  The robust pattern: keep the handle alive, and when
    // showing, force it forward with SetWindowPos(HWND_TOPMOST) + SetForegroundWindow.
    static class WindowOps
    {
        [DllImport("user32.dll")]
        static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

        [DllImport("user32.dll")]
        static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        static extern IntPtr GetForegroundWindow();

        private static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        private static readonly IntPtr HWND_TOP = IntPtr.Zero;
        // SWP flags: do not move, do not resize, do not change Z normally.
        private const uint SWP_NOSIZE = 0x01, SWP_NOMOVE = 0x02, SWP_NOACTIVATE = 0x10, SWP_NOZORDER = 0x04;
        private const int SW_SHOW = 5, SW_RESTORE = 9, SW_SHOWNA = 8;

        public static void ShowToFront(IntPtr hwnd)
        {
            try
            {
                ShowWindow(hwnd, SW_RESTORE);
                ShowWindow(hwnd, SW_SHOW);
                // Pop to top-most briefly so it beats whatever currently has focus,
                // then hand focus to us.  The brief topmost prevents the
                // "restored behind other windows / off-screen" failure mode.
                SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
                SetWindowPos(hwnd, HWND_TOP, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE);
                SetForegroundWindow(hwnd);
            }
            catch { }
        }

        // Force-restore the window to an explicit size and bring it to the front.
        // Used after minimize-to-tray when the DWM frame is stuck in the minimized
        // (tiny) geometry and WinForms alone will not restore the client area.
        public static void RestoreSizeToFront(IntPtr hwnd, int cx, int cy)
        {
            try
            {
                ShowWindow(hwnd, SW_RESTORE);
                // SWP_NOZORDER=0x4 : keep Z-order from being forced behind.
                SetWindowPos(hwnd, IntPtr.Zero, 0, 0, cx, cy, 0x4 | SWP_NOZORDER);
                SetWindowPos(hwnd, HWND_TOP, 0, 0, cx, cy, SWP_NOZORDER);
                SetForegroundWindow(hwnd);
            }
            catch { }
        }

        public static void MinimizeToTray(IntPtr hwnd)
        {
            try { ShowWindow(hwnd, SW_SHOWNA); }
            catch { }
        }

        // Smoothly move + resize the window to (cx,cy,w,h) in screen pixels.
        // SWP_NOZORDER|SWP_NOACTIVATE|SWP_NOSENDCHANGING keep the Z-order and focus
        // stable during the scale animation so it doesn't flicker or steal focus.
        private const uint SWP_NOSENDCHANGING = 0x0800;
        public static void ScaleWindow(IntPtr hwnd, int cx, int cy, int w, int h)
        {
            try
            {
                SetWindowPos(hwnd, IntPtr.Zero, cx, cy, w, h,
                    SWP_NOZORDER | SWP_NOACTIVATE | SWP_NOSENDCHANGING);
            }
            catch { }
        }
    }

    static class DwmApi
    {
        [DllImport("dwmapi.dll")]
        static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

        // DWMWA_BORDER_COLOR = 34 (Win11).  Set to 0 for no border tint.
        // DWMWA_CAPTION_COLOR = 33 (Win11).  Set to 0 for no caption tint.
        private static void SetBorderAndCaption(IntPtr hwnd)
        {
            try
            {
                int zero = 0;
                DwmSetWindowAttribute(hwnd, 33, ref zero, 4); // DWMWA_CAPTION_COLOR
                DwmSetWindowAttribute(hwnd, 34, ref zero, 4); // DWMWA_BORDER_COLOR
            }
            catch { }
        }

        // DWMWA_USE_WINDOW_CORNER_PREF = 33.  WND_CORNERPREF_DONOTROUND = 1 (Win11 22621+).
        // We call it after border/caption to avoid conflict.
        private static void SetCornerPref(IntPtr hwnd)
        {
            try
            {
                int corner = 1; // DWMWA_WINDOW_CORNER_PREFERENCE, DONOTROUND
                DwmSetWindowAttribute(hwnd, 35, ref corner, 4); // DWMWA_WINDOW_CORNER_PREFERENCE
            }
            catch { }
        }

        // DWMWA_SYSTEMBACKDROP_TYPE = 32 (Win11 22000+).  Mica=2, Acrylic=4, None=0.
        public static void ApplyMica(IntPtr hwnd)
        {
            SetBorderAndCaption(hwnd);
            try
            {
                int type = 2; // Mica
                DwmSetWindowAttribute(hwnd, 32, ref type, 4);
            }
            catch { }
            SetCornerPref(hwnd);
        }

        public static void ApplyAcrylic(IntPtr hwnd)
        {
            SetBorderAndCaption(hwnd);
            try
            {
                int type = 4; // Acrylic
                DwmSetWindowAttribute(hwnd, 32, ref type, 4);
            }
            catch { }
            SetCornerPref(hwnd);
        }

        public static void ApplyNone(IntPtr hwnd)
        {
            try
            {
                int type = 0;
                DwmSetWindowAttribute(hwnd, 32, ref type, 4);
            }
            catch { }
        }
    }

    // Bump the Windows timer resolution to 1ms so the WinForms message-pump timer
    // can deliver ~16ms (60fps) ticks smoothly.  Default Windows resolution is ~15ms,
    // which causes visible stutter in the orbit animation.
    internal sealed class TimerResolution : IDisposable
    {
        [DllImport("winmm.dll")]
        private static extern uint timeBeginPeriod(int period);
        [DllImport("winmm.dll")]
        private static extern uint timeEndPeriod(int period);

        public TimerResolution()
        {
            try { timeBeginPeriod(1); } catch { }
        }

        public void Dispose()
        {
            try { timeEndPeriod(1); } catch { }
        }
    }

    internal static class Program
    {
        [STAThread]
        private static void Main(string[] args)
        {
            if (args.Length > 0 && args[0] == "--watch-desktop")
            {
                try { DesktopVisibility.Watch(args); }
                catch (Exception error) { OrbitSession.Log("Desktop visibility watchdog: " + error.Message); }
                return;
            }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            string instanceName = @"Local\DesktopOrbit." + WindowsIdentity.GetCurrent().User.Value;
            using (var mutex = new Mutex(false, instanceName))
            using (var showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, instanceName + ".Show"))
            using (var applySignal = new EventWaitHandle(false, EventResetMode.AutoReset, instanceName + ".Apply"))
            using (var exitSignal = new EventWaitHandle(false, EventResetMode.AutoReset, instanceName + ".Exit"))
            {
                bool stop = Array.Exists(args, arg => arg == "--exit");
                bool ellipse = Array.Exists(args, arg => arg == "--apply-ellipse");
                bool apply = ellipse || Array.Exists(args, arg => arg == "--apply");
                bool ownsMutex;
                try { ownsMutex = mutex.WaitOne(0); }
                catch (AbandonedMutexException) { ownsMutex = true; }

                if (!ownsMutex)
                {
                    if (stop)
                        exitSignal.Set();
                    else if (apply)
                        applySignal.Set();
                    else
                        showSignal.Set();
                    return;
                }

                try
                {
                    if (stop)
                        return;
                    using (new TimerResolution())
                    {
                    using (var window = new OrbitWindow(apply, ellipse))
                    {
                        IntPtr handle = window.Handle;
                        var wait = ThreadPool.RegisterWaitForSingleObject(showSignal, (state, timedOut) =>
                        {
                            try { window.BeginInvoke((Action)window.ShowControls); }
                            catch (InvalidOperationException) { }
                        }, null, Timeout.Infinite, false);
                        var applyWait = ThreadPool.RegisterWaitForSingleObject(applySignal, (state, timedOut) =>
                        {
                            try { window.BeginInvoke((Action)window.ApplyFromRequest); }
                            catch (InvalidOperationException) { }
                        }, null, Timeout.Infinite, false);
                        var exitWait = ThreadPool.RegisterWaitForSingleObject(exitSignal, (state, timedOut) =>
                        {
                            try { window.BeginInvoke((Action)window.ExitProgram); }
                            catch (InvalidOperationException) { }
                        }, null, Timeout.Infinite, false);
                        try { Application.Run(window); }
                        finally
                        {
                            wait.Unregister(null);
                            applyWait.Unregister(null);
                            exitWait.Unregister(null);
                        }
                    }
                    }
                }
                finally
                {
                    mutex.ReleaseMutex();
                }
            }
        }
    }

    internal sealed class OrbitWindow : Form
    {
        private const string AppName = "鬼7";
        // Themes: the 4 color roles are read live from the active theme so every control
        // recolors when the user switches 亮色 / 暗黑 / 类iOS亚克力.
        internal static class Theme
        {
            public enum Kind { Light = 0, Dark = 1, Ios = 2 }
            public static Kind Active = Kind.Dark;      // default: 暗黑 (per requirement)
            public static bool Material = true;        // 类iOS亚克力 look (rounded, soft)

            public static readonly string[] Names = { "亮色", "暗黑", "类iOS亚克力" };

            public static Color Surface { get {
                switch (Active)
                {
                    case Kind.Dark: return Color.FromArgb(22, 26, 34);
                    case Kind.Ios:  return Color.FromArgb(30, 33, 40);
                    default:        return Color.FromArgb(246, 248, 252);
                }
            } }
            public static Color Card { get {
                switch (Active)
                {
                    case Kind.Dark: return Color.FromArgb(30, 35, 45);
                    case Kind.Ios:  return Color.FromArgb(38, 42, 52);
                    default:        return Color.White;
                }
            } }
            public static Color Ink { get {
                switch (Active)
                {
                    case Kind.Dark: return Color.FromArgb(232, 238, 245);
                    case Kind.Ios:  return Color.FromArgb(236, 240, 246);
                    default:        return Color.FromArgb(22, 34, 54);
                }
            } }
            public static Color Muted { get {
                switch (Active)
                {
                    case Kind.Dark: return Color.FromArgb(150, 160, 175);
                    case Kind.Ios:  return Color.FromArgb(155, 165, 180);
                    default:        return Color.FromArgb(76, 95, 119);
                }
            } }
            public static Color Accent { get {
                switch (Active)
                {
                    case Kind.Dark: return Color.FromArgb(86, 156, 255);
                    case Kind.Ios:  return Color.FromArgb(98, 165, 255);
                    default:        return Color.FromArgb(33, 88, 178);
                }
            } }
        }
        private static Color Surface { get { return Theme.Surface; } }
        private static Color Ink { get { return Theme.Ink; } }
        private static Color Muted { get { return Theme.Muted; } }
        private static Color Accent { get { return Theme.Accent; } }
        private static Color CardColor { get { return Theme.Card; } }

        private static readonly string SettingsPath = Path.Combine(OrbitSession.StateDirectory, "Settings.txt");
        private static readonly string SourceSettingsPath = Path.Combine(OrbitSession.StateDirectory, "Source.txt");
        private SmoothOrbitSession session;
        private readonly System.Windows.Forms.Timer timer;
        private readonly System.Windows.Forms.Timer uiAnimTimer;
        private readonly Stopwatch clock = new Stopwatch();
        private readonly ComboBox shape;
        private readonly ComboBox rotationMode;
        private readonly ComboBox direction;
        private readonly Label directionLabel;
        private readonly TrackBar speed;
        private readonly TrackBar tilt;
        private readonly TrackBar size;
        private readonly TrackBar horizontal;
        private readonly TrackBar vertical;
        private readonly Button play;
        private readonly Button restore;
        private readonly Label status;
        private readonly NotifyIcon tray;
        private readonly ToolStripMenuItem trayPlay;
        private readonly ToolStripMenuItem trayRestore;
        private readonly CheckBox autoStart;
        private readonly TextBox folderBox;
        private readonly ComboBox sourceMode;
        private readonly ComboBox themeChoice;
        private readonly TrackBar opacityBar;
        private string selectedFolder = null;
        // Multi-source model: each entry is one source folder ("" = the desktop) with its
        // own 来源模式 (0 = 自动识别, 1 = 手动指定). Icons are the union across entries,
        // deduped by full path; a 手动 entry's checked items override an 自动 entry.
        private readonly List<SourceEntry> sources = new List<SourceEntry>();
        private Panel sourcePanel;
        private Panel sourceRowsHost;
        private Panel listHost;
        private CheckedListBox manualList;
        private Panel manualPanel;
        private CheckBox placeToDesktop;
        private readonly List<string> manualIcons = new List<string>();
        private readonly Icon appIcon;
        private readonly bool autoApply;

        private bool active;
        private bool running;
        private bool exitRequested;
        private bool resourcesDisposed;
        private bool hidingToTray;
        // Window scale-animation state (smooth show/hide, "由小到大 / 由大到小").
        private Size windowScaleFrom, windowScaleTo;
        private Point windowScaleCenter;
        private int windowScaleDuration;
        private bool windowAnimRunning;
        private Action windowAnimDone;
        private readonly Stopwatch windowAnimClock = new Stopwatch();
        // Parallel opacity fade so the scale-up/down has no hard "vanish" edge
        // (the minimize-residual the user saw).  baseOpacity is the user's 透明度
        // setting; we drive Opacity = baseOpacity * fade during the animation and
        // restore it when done (to baseOpacity on show, 0 is set right before Hide()).
        private double windowAnimBaseOpacity;
        private bool windowAnimFading;
        private double turns;
        private double lastFrame;
        private double lastCheck;
        private Rectangle screenArea;

        internal OrbitWindow(bool autoApply, bool ellipse)
        {
            this.autoApply = autoApply;
            session = new SmoothOrbitSession(ShowControls, () => RestoreOriginal(true));
            timer = new System.Windows.Forms.Timer();
            timer.Tick += (s, e) => Animate();
            uiAnimTimer = new System.Windows.Forms.Timer();
            uiAnimTimer.Interval = 16;
            uiAnimTimer.Tick += (s, e) => OnUiAnimTick();
            windowAnimDone = null;
            Text = AppName;
            appIcon = Icon.ExtractAssociatedIcon(Application.ExecutablePath) ?? SystemIcons.Application;
            Icon = appIcon;
            Font = new Font("Microsoft YaHei UI", 10F);
            ForeColor = Ink;
            BackColor = Surface;
            // No automatic scaling: ClientSize used as physical device pixels.
            AutoScaleMode = AutoScaleMode.None;
            StartPosition = FormStartPosition.CenterScreen;
            // S2 standard: options + 2 sources + manual panel (list ~180px) + buttons fit in one screen.
            ClientSize = new Size(1018, 1040);
            MinimumSize = new Size(760, 900);
            FormBorderStyle = FormBorderStyle.Sizable;
            MaximizeBox = true;

            var grid = new TableLayoutPanel
            {
                Dock = DockStyle.Fill, Padding = new Padding(20, 17, 20, 12), ColumnCount = 1,
                RowCount = 7, BackColor = Surface
            };
            grid.RowStyles.Add(new RowStyle(SizeType.Absolute, 59));
            // row0 heading, row1 options, row2 manual-pick (hidden in auto mode),
            // row3 status, row4 buttons, row5 hint.
            grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            // row2 multi-source panel (flexible, auto-sized by content)
            grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            // row3 manual-pick row is flexible so it grows when the window is enlarged.
            grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            // row4 status, row5 buttons, row6 hint
            grid.RowStyles.Add(new RowStyle(SizeType.Absolute, 36));
            grid.RowStyles.Add(new RowStyle(SizeType.Absolute, 46));
            grid.RowStyles.Add(new RowStyle(SizeType.Absolute, 24));
            Controls.Add(grid);

            var heading = new Label
            {
                Text = AppName, AutoSize = true, Margin = new Padding(0, 2, 0, 0),
                Font = new Font("Microsoft YaHei UI", 20F, FontStyle.Bold), ForeColor = Ink
            };
            grid.Controls.Add(heading, 0, 0);

            var options = new TableLayoutPanel
            {
                Dock = DockStyle.Fill, Margin = Padding.Empty, Padding = new Padding(12, 9, 8, 6),
                BackColor = CardColor, ColumnCount = 3, RowCount = 13,
                AutoScroll = true
            };
            options.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 112));
            options.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            options.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 104));
            // Fixed row heights so sliders never collapse; panel scrolls if needed.
            int[] rowHeights = { 30, 30, 30, 34, 34, 34, 34, 34, 30, 30, 30, 30, 34 };
            for (int row = 0; row < rowHeights.Length; row++)
                options.RowStyles.Add(new RowStyle(SizeType.Absolute, rowHeights[row]));
            grid.Controls.Add(options, 0, 1);

            shape = AddChoice(options, 0, "路径",
                OrbitShapes.Names[0], OrbitShapes.Names[1], OrbitShapes.Names[2],
                OrbitShapes.Names[3], OrbitShapes.Names[4], OrbitShapes.Names[5],
                OrbitShapes.Names[6], OrbitShapes.Names[7]);
            rotationMode = AddChoice(options, 1, "旋转模式", "自动分圈", "单层旋转", "双层对向旋转");
            direction = AddChoice(options, 2, "方向", "顺时针", "逆时针");
            directionLabel = (Label)options.GetControlFromPosition(0, 2);
            speed = AddSlider(options, 3, "转速", 1, 30, 5, "°/秒");
            size = AddSlider(options, 4, "大小", 60, 100, 92, "%");
            tilt = AddSlider(options, 5, "椭圆倾角", -90, 90, 0, "°");
            horizontal = AddSlider(options, 6, "水平位置", -100, 100, 0, "%");
            vertical = AddSlider(options, 7, "垂直位置", -100, 100, 0, "%");
            folderBox = AddFolderPicker(options, 8);
            sourceMode = AddChoice(options, 9, "来源模式", "自动识别全部", "手动指定", "自动+手动");
            autoStart = AddCheckbox(options, 10, "开机自启");
            try { autoStart.Checked = AutoStart.IsEnabled(); }
            catch { autoStart.Checked = false; }
            autoStart.CheckedChanged += (sender, args) => ToggleAutoStart();

            // 主题 + 透明度（类iOS亚克力质感）
            themeChoice = AddChoice(options, 11, "主题", Theme.Names[0], Theme.Names[1], Theme.Names[2]);
            themeChoice.SelectedIndex = (int)Theme.Active;
            themeChoice.SelectedIndexChanged += (sender, args) =>
            {
                Theme.Active = (Theme.Kind)themeChoice.SelectedIndex;
                PersistUi("theme", themeChoice.SelectedIndex.ToString());
                ApplyTheme();
                ApplyWindowBackdrop();
            };
            opacityBar = AddSlider(options, 12, "透明度", 40, 100, 100, "%");
            opacityBar.ValueChanged += (sender, args) =>
            {
                Opacity = opacityBar.Value / 100.0;
                PersistUi("opacity", opacityBar.Value.ToString());
            };

            sourceMode.SelectedIndexChanged += (sender, args) =>
            {
                if (sources.Count > 0)
                    sources[0].Mode = sourceMode.SelectedIndex;
                SaveSettings();
                SaveSourceSettings();
                UpdateManualVisibility();
            };
            shape.SelectedIndex = ellipse ? 1 : 0; // 0 = 平圆, 1 = 椭圆
            LoadSettings();
            UpdateTiltEnabled();
            UpdateDirectionLabel();
            shape.SelectedIndexChanged += (sender, args) =>
            {
                SaveSettings();          // commit the shape we just left
                ApplyShapeValues(shape.SelectedIndex); // load the new shape's params
                GeometryChanged(sender, args);
            };
            rotationMode.SelectedIndexChanged += GeometryChanged;
            direction.SelectedIndexChanged += (sender, args) => SaveSettings();
            speed.ValueChanged += (sender, args) => SaveSettings();
            size.ValueChanged += GeometryChanged;
            tilt.ValueChanged += GeometryChanged;
            horizontal.ValueChanged += GeometryChanged;
            vertical.ValueChanged += GeometryChanged;

            status = new Label
            {
                Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true,
                Margin = Padding.Empty, ForeColor = Muted
            };
            if (sources.Count == 0)
                sources.Add(new SourceEntry("", 0)); // always at least one source (desktop, auto)
            BuildSourcePanel();
            grid.Controls.Add(sourcePanel, 0, 2);
            BuildManualPanel();
            grid.Controls.Add(manualPanel, 0, 3);
            grid.Controls.Add(status, 0, 4);
            LoadSourceSettings();
            RefreshSourceRows(); // reflect the loaded multi-source list
            UpdateManualVisibility();

            var buttons = new TableLayoutPanel
            {
                Dock = DockStyle.Fill, Margin = Padding.Empty, ColumnCount = 3, RowCount = 1
            };
            for (int col = 0; col < 3; col++)
                buttons.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F / 3F));
            grid.Controls.Add(buttons, 0, 5);
            play = AddButton(buttons, 0, "开始旋转", true, ToggleMotion);
            restore = AddButton(buttons, 1, "恢复原位", false, () => RestoreOriginal(true));
            AddButton(buttons, 2, "查看动画", false, ShowAnimation);

            var hint = new Label
            {
                Dock = DockStyle.Fill, TextAlign = ContentAlignment.BottomLeft, ForeColor = Muted,
                Font = new Font("Microsoft YaHei UI", 8.5F), Margin = Padding.Empty,
                Text = "旋转时关窗会收起到托盘。停止时可点击「恢复原位」。开机自启默认关闭。"
            };
            grid.Controls.Add(hint, 0, 6);

            var trayMenu = new ContextMenuStrip();
            trayMenu.Items.Add("打开控制面板", null, (sender, args) => ShowControls());
            trayPlay = (ToolStripMenuItem)trayMenu.Items.Add("开始旋转", null, (sender, args) => ToggleMotion());
            trayRestore = (ToolStripMenuItem)trayMenu.Items.Add("恢复原位", null, (sender, args) => RestoreOriginal(true));
            trayMenu.Items.Add(new ToolStripSeparator());
            trayMenu.Items.Add("查看动画", null, (sender, args) => ShowAnimation());
            trayMenu.Items.Add("恢复并退出", null, (sender, args) => ExitProgram());
            tray = new NotifyIcon
            {
                Icon = appIcon, Text = AppName, ContextMenuStrip = trayMenu, Visible = true
            };
            tray.DoubleClick += (sender, args) => ShowControls();
            UpdateControls("待开始");
            if (autoApply)
                Opacity = 0;

            // Restore persisted theme + opacity, then apply them.
            int themeIdx;
            if (int.TryParse(Persisted("theme"), out themeIdx) && themeIdx >= 0 && themeIdx < Theme.Names.Length)
                themeChoice.SelectedIndex = themeIdx;
            int opIdx;
            if (int.TryParse(Persisted("opacity"), out opIdx) && opIdx >= 40 && opIdx <= 100)
                opacityBar.Value = opIdx;
            Opacity = opacityBar.Value / 100.0;
            Theme.Active = (Theme.Kind)themeChoice.SelectedIndex;
            ApplyTheme();
            ApplyWindowBackdrop();
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            if (OrbitSession.CanRestore && !RestoreOriginal(true))
            {
                ShowControls();
                return;
            }
            if (!autoApply)
                return;
            if (StartMotion())
                HideToTray();
            else
                ShowControls();
            Opacity = 1;
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (WindowState == FormWindowState.Minimized && tray != null && !hidingToTray)
                HideToTray();
        }

        internal void ShowControls()
        {
            // Only play the scale-up + fade-in when the window is currently hidden
            // (came back from the tray).  For the normal "control already visible"
            // cases, just make sure it's up front — no animation, no opacity clobber.
            bool fromTray = !Visible;
            ShowInTaskbar = true;
            WindowState = FormWindowState.Normal;
            if (fromTray)
                Opacity = 0; // start invisible; the scale-up will fade it back in
            Show();
            // Force exact full size in case the DWM frame is stuck in a collapsed
            // geometry; only override when the client area is below the minimum.
            var min = MinimumSize;
            if (ClientSize.Width < min.Width || ClientSize.Height < min.Height)
                WindowOps.RestoreSizeToFront(Handle, min.Width, min.Height);
            else
                WindowOps.ShowToFront(Handle);
            Activate();
            if (fromTray)
                StartWindowScaleAnimation(0.6, 1.0, null); // 由小到大 + 淡入
        }

        private void HideToTray()
        {
            // Hide the window to the tray WITHOUT leaving it in the Minimized state.
            // Minimizing (WindowState=Minimized) parks a visible window at the
            // bottom-left of the screen, which the user does not want.  Hiding from
            // a Normal state is safe: the DWM frame is not collapsed, so the next
            // Show() restores the exact layout.  We snap back to Normal first only
            // when currently minimized, to avoid the collapsed-frame path.
            // Guard against re-entrancy: a scale animation or a previous Hide is
            // already in flight.  The hidingToTray flag stays true for the whole
            // async scale-down so OnResize (triggered by ScaleWindow) does not
            // re-trigger HideToTray mid-animation.
            if (hidingToTray)
                return;
            hidingToTray = true;
            // 由大到小: animate down to a small scale, then hide.  Hiding from a
            // Normal state keeps the DWM frame layout intact so the next Show()
            // restores the exact position.  The scale-down gives the smooth
            // transition the user expects instead of an instant vanish.
            StartWindowScaleAnimation(1.0, 0.6, () =>
            {
                try
                {
                    ShowInTaskbar = false;
                    if (WindowState == FormWindowState.Minimized)
                        WindowState = FormWindowState.Normal;
                    Hide();
                }
                finally
                {
                    hidingToTray = false;
                }
            });
        }

        // --- Smooth window scale animation ("由小到大 / 由大到小") ---------------------
        // Top-tier WinForms pattern: animate the actual window bounds around the
        // window center with an ease-out cubic curve, driven by a message-pump
        // System.Windows.Forms.Timer (no cross-thread marshaling).  SetWindowPos with
        // SWP_NOZORDER|SWP_NOACTIVATE|SWP_NOSENDCHANGING keeps Z-order and focus
        // stable while the geometry changes.

        private void StartWindowScaleAnimation(double from, double to, Action done)
        {
            if (!Visible || !IsHandleCreated)
            {
                if (done != null) done();
                return;
            }
            int fw = Width, fh = Height;
            windowScaleCenter = new Point(Left, Top);
            windowScaleFrom = new Size((int)(fw * from), (int)(fh * from));
            windowScaleTo = new Size((int)(fw * to), (int)(fh * to));
            // Fade in parallel with the scale.  Shrink → fade out (to); grow → fade in.
            windowAnimFading = to < from;
            windowAnimBaseOpacity = Opacity;
            windowAnimClock.Restart();
            windowScaleDuration = 180;
            windowAnimDone = done;
            windowAnimRunning = true;
            uiAnimTimer.Interval = 16;
            uiAnimTimer.Start();
        }

        private void OnUiAnimTick()
        {
            if (!windowAnimRunning) { uiAnimTimer.Stop(); return; }
            double t = Math.Min(1.0, windowAnimClock.Elapsed.TotalMilliseconds / windowScaleDuration);
            // Ease-out cubic: fast start, gentle settle.  Smooth, no overshoot.
            double e = 1 - Math.Pow(1 - t, 3);
            int w = (int)(windowScaleFrom.Width + (windowScaleTo.Width - windowScaleFrom.Width) * e);
            int h = (int)(windowScaleFrom.Height + (windowScaleTo.Height - windowScaleFrom.Height) * e);
            // Keep the same top-left anchor so the window scales from that corner.
            int cx = windowScaleCenter.X + (windowScaleFrom.Width - w) / 2;
            int cy = windowScaleCenter.Y + (windowScaleFrom.Height - h) / 2;
            try { WindowOps.ScaleWindow(Handle, cx, cy, w, h); }
            catch { }
            // Parallel opacity fade: growing → 0..base, shrinking → base..0.
            if (windowAnimFading)
            {
                double fade = windowAnimBaseOpacity * (1 - e);
                Opacity = Math.Max(0.0, Math.Min(1.0, fade));
            }
            if (t >= 1.0)
            {
                windowAnimRunning = false;
                uiAnimTimer.Stop();
                if (!windowAnimFading)
                    Opacity = windowAnimBaseOpacity; // show: restore the user's 透明度
                if (windowAnimDone != null)
                {
                    Action cb = windowAnimDone;
                    windowAnimDone = null;
                    cb();
                }
            }
        }

        private void ShowAnimation()
        {
            if (!active && !StartMotion())
                return;
            if (!running)
                Resume();

            HideToTray();
            try
            {
                DesktopShell.ShowDesktop();
            }
            catch (Exception error)
            {
                OrbitSession.Log("Show desktop error: " + error);
                ShowControls();
                MessageBox.Show(this, "动画正在运行。按 Win + D 查看桌面。", AppName);
            }
        }

        internal void ApplyFromRequest()
        {
            if (!active && !StartMotion())
                return;
            if (!running)
                Resume();
            HideToTray();
        }

        internal void ExitProgram()
        {
            // Instant, animation-free exit: fade the window out quickly so the desktop
            // icon restore happens without the UI freezing on screen (the "close blank
            // period" the user saw).  Stop any in-flight scale animation first.
            windowAnimRunning = false;
            uiAnimTimer.Stop();
            Opacity = 0;
            exitRequested = true;
            Close();
            exitRequested = false;
        }

        private bool StartMotion()
        {
            try
            {
                int mode = sourceMode.SelectedIndex;            // 0 自动 / 1 手动 / 2 自动+手动
                bool wantManualOnly = mode == 1;
                bool hybrid = mode == 2;
                bool wantAuto = mode == 0 || hybrid;
                bool placeDesktop = wantManualOnly && placeToDesktop != null && placeToDesktop.Checked;
                // Key includes the full multi-source set so adding/removing a source
                // (or changing its mode) forces a fresh session.
                string srcSig = String.Join(";",
                    sources.Select(s => s.Mode + ":" + s.Folder));
                string key = wantManualOnly
                    ? (placeDesktop ? ("manual:desktop;" + srcSig + ";" + AllManualIcons().Count()) : ("manual:overlay;" + srcSig))
                    : (hybrid ? ("hybrid;" + srcSig + ";" + AllManualIcons().Count()) : ("src;" + srcSig));
                if (placeDesktop)
                {
                    // Turn the chosen items into real, clickable desktop shortcuts.
                    foreach (var path in AllManualIcons())
                        ShortcutManager.Create(path, System.IO.Path.GetFileNameWithoutExtension(path));
                }
                if (session == null || session.SourceKey != key)
                {
                    session.Dispose();
                    // "放到桌面" / 纯手动 overlay use "" (no shell-view move); auto & hybrid drive the folder.
                    string folder = (wantManualOnly && !placeDesktop) ? "" : CurrentFolder();
                    session = new SmoothOrbitSession(ShowControls, () => RestoreOriginal(true), folder);
                    session.SourceKey = key;
                    if (wantManualOnly && !placeDesktop)
                        session.SetManualIcons(AllManualIcons());
                    else if (hybrid)
                        session.SetHybrid(AllManualIcons());
                }
                session.Start();
                screenArea = Screen.PrimaryScreen.WorkingArea;
                ConfigurePath();
                turns = 0;
                session.Draw(turns);
                active = true;
                lastCheck = 0;
                clock.Restart();
                Resume();
                OrbitSession.Log(String.Format("Started: {0} icons, {1} rings, shape={2}, mode={3}",
                    session.IconCount, session.RingCount, shape.Text, rotationMode.Text));
                return true;
            }
            catch (Exception error)
            {
                MotionFailed(error);
                return false;
            }
        }

        private void ToggleMotion()
        {
            if (!active)
            {
                StartMotion();
                return;
            }
            if (running)
            {
                running = false;
                timer.Interval = 300;
                timer.Enabled = true;
                UpdateMotionStatus();
            }
            else
            {
                Resume();
            }
        }

        private void Resume()
        {
            lastFrame = clock.Elapsed.TotalSeconds;
            running = true;
            timer.Interval = session.AdaptiveInterval;
            timer.Enabled = true;
            UpdateMotionStatus();
        }

        private void ConfigurePath()
        {
            var orbitShape = OrbitShapes.Parse(shape.Text);
            bool ellipse = orbitShape == OrbitShape.Ellipse ||
                           orbitShape == OrbitShape.ObliqueLeft || orbitShape == OrbitShape.ObliqueRight;
            session.Configure(orbitShape, ellipse, size.Value, tilt.Value, horizontal.Value, vertical.Value,
                (RotationMode)rotationMode.SelectedIndex);
        }

        private void UpdateTiltEnabled()
        {
            // tilt only applies to the ellipse / oblique-ring shapes
            int i = shape.SelectedIndex;
            tilt.Enabled = i == 1 || i == 2 || i == 3;
        }

        private void UpdateDirectionLabel()
        {
            string caption = rotationMode.SelectedIndex == (int)RotationMode.CounterRotating ? "外圈方向" : "方向";
            directionLabel.Text = caption;
            direction.AccessibleName = caption;
        }

        private void GeometryChanged(object sender, EventArgs args)
        {
            UpdateTiltEnabled();
            UpdateDirectionLabel();
            SaveSettings();
            if (!active)
                return;
            try
            {
                ConfigurePath();
                session.Draw(turns);
                UpdateMotionStatus();
            }
            catch (Exception error)
            {
                MotionFailed(error);
            }
        }

        private void Animate()
        {
            try
            {
                if (!active || !running)
                    return;
                double now = clock.Elapsed.TotalSeconds;
                if (now - lastCheck >= 1.5)
                {
                    lastCheck = now;
                    if (screenArea != Screen.PrimaryScreen.WorkingArea || session.NeedsRestore())
                    {
                        if (RestoreOriginal(false))
                            UpdateControls("桌面发生变化，已恢复原位。");
                        return;
                    }
                }
                double signedSpeed = direction.SelectedIndex == 0 ? speed.Value : -speed.Value;
                // Smooth motion: advance by the real elapsed time.  The WinForms
                // message-pump timer fires on the UI thread at a steady interval
                // (16ms default), so dt is small and stable.  We still clamp to
                // 100ms to guard against system hiccups (e.g. debugger, GC pause)
                // without making icons jump.
                double dt = Math.Min(0.1, Math.Max(0.001, now - lastFrame));
                turns = (turns + dt * signedSpeed / 360) % 1;
                lastFrame = now;
                session.Draw(turns);
            }
            catch (Exception error)
            {
                MotionFailed(error);
            }
        }

        private void MotionFailed(Exception error)
        {
            OrbitSession.Log("Motion error: " + error);
            if (RestoreOriginal(false))
                UpdateControls("旋转已停止。 " + error.Message);
            ShowControls();
        }

        private bool RestoreOriginal(bool showFailure)
        {
            timer.Enabled = false;
            clock.Stop();
            active = false;
            running = false;
            try
            {
                int restored = session.Restore();
                // Remove only the shortcuts we created (recognizable prefix), never the
                // user's own desktop items.
                int removed = ShortcutManager.RemoveAll();
                if (removed > 0)
                    OrbitSession.Log("Removed placed shortcuts: " + removed);
                if (restored > 0)
                    OrbitSession.Log("Restored: " + restored + " icons");
                UpdateControls(restored > 0 ? String.Format("已恢复 {0} 个图标的原位", restored) : "待开始");
                return true;
            }
            catch (Exception error)
            {
                OrbitSession.Log("Restore error: " + error);
                UpdateControls("恢复未完成。可点击「恢复原位」重试。");
                if (showFailure)
                    MessageBox.Show(this, error.Message, AppName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return false;
            }
        }

        // Recolor the whole control window for the active theme (亮色/暗黑/类iOS亚克力).
        private void ApplyTheme()
        {
            ForeColor = Ink;
            RecolorTree(this);
            if (themeChoice != null) themeChoice.ForeColor = Ink;
            if (status != null) status.ForeColor = Muted;
        }

        // Win11 Mica / Acrylic backdrop.  Mica for 亮色+暗黑, Acrylic for 类iOS亚克力.
        private void ApplyWindowBackdrop()
        {
            if (IsHandleCreated == false) return;
            // Win11 Mica/Acrylic: DWM composites the glass backdrop BEHIND the window
            // frame automatically.  We do NOT need to make the client area transparent
            // (that's what Win11's DWM does for us).  We just tell DWM which backdrop
            // type to use via DwmSetWindowAttribute.  The opaque BackColor we already
            // set stays; it sits on top of the Mica/Acrylic layer.
            //
            // NOTE: Form.BackColor = Color.Transparent is NOT supported by WinForms
            // (throws ArgumentException).  Only Control.BackColor can be Transparent.
            // So we leave the form's BackColor alone and let DWM handle the rest.
            switch (Theme.Active)
            {
                case Theme.Kind.Ios:  DwmApi.ApplyAcrylic(Handle); break;
                case Theme.Kind.Dark:
                case Theme.Kind.Light: DwmApi.ApplyMica(Handle); break;
            }
        }
        // Walk a control tree, recoloring containers as cards and inputs/text as theme-aware.
        private void RecolorTree(Control root)
        {
            bool card = (root is TableLayoutPanel)
                || (root == sourceRowsHost) || (root == listHost) || (root == manualPanel);
            if (root is Panel || root is TableLayoutPanel)
            {
                if (root == this)
                {
                    // The form's BackColor must stay opaque (WinForms doesn't
                    // support Form.BackColor = Color.Transparent).  DWM Mica/Acrylic
                    // composites the glass backdrop BEHIND the window automatically
                    // on Win11; we just tell it which backdrop via DwmSetWindowAttribute.
                    root.BackColor = Surface;
                }
                else root.BackColor = card ? CardColor : Surface;
                root.ForeColor = Ink;
            }
            if (root is Button)
            {
                var b = (Button)root;
                if (b == play) { b.BackColor = Accent; b.ForeColor = Color.White; b.FlatAppearance.BorderColor = Accent; }
                else { b.BackColor = CardColor; b.ForeColor = Ink; b.FlatAppearance.BorderColor = CardBorder(); }
            }
            if (root is TextBox) { var tb = (TextBox)root; tb.BackColor = CardColor; tb.ForeColor = Ink; }
            if (root is ComboBox) { var cb = (ComboBox)root; cb.BackColor = CardColor; cb.ForeColor = Ink; }
            if (root is CheckedListBox) { var cl = (CheckedListBox)root; cl.BackColor = CardColor; cl.ForeColor = Ink; }
            if (root is TrackBar) ((TrackBar)root).BackColor = CardColor;
            if (root is Label) { var l = (Label)root; if (l.ForeColor != Muted) l.ForeColor = Ink; }
            foreach (Control child in root.Controls)
                RecolorTree(child);
        }

        private static Color CardBorder()
        {
            return Theme.Active == Theme.Kind.Light ? Color.FromArgb(213, 222, 234) : Color.FromArgb(70, 78, 94);
        }
        private void UpdateMotionStatus()
        {
            UpdateControls(String.Format("{0}  ·  {1}  ·  {2} 个图标 / {3} 圈",
                running ? "旋转中" : "已暂停", rotationMode.Text, session.IconCount, session.RingCount));
        }

        private void UpdateControls(string message)
        {
            status.Text = message;
            play.Text = running ? "暂停旋转" : active ? "继续旋转" : "开始旋转";
            trayPlay.Text = play.Text;
            restore.Enabled = trayRestore.Enabled = session.CanRestore;
            tray.Text = active ? AppName + (running ? " · 旋转中" : " · 已暂停") : AppName;
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (active && !exitRequested && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                HideToTray();
                base.OnFormClosing(e);
                return;
            }
            if (!RestoreOriginal(e.CloseReason == CloseReason.UserClosing) && e.CloseReason == CloseReason.UserClosing)
                e.Cancel = true;
            base.OnFormClosing(e);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && !resourcesDisposed)
            {
                resourcesDisposed = true;
                timer.Dispose();
                uiAnimTimer.Dispose();
                session.Dispose();
                if (tray != null)
                {
                    tray.Visible = false;
                    tray.ContextMenuStrip.Dispose();
                    tray.Dispose();
                }
                if (appIcon != null && appIcon != SystemIcons.Application)
                    appIcon.Dispose();
            }
            base.Dispose(disposing);
        }

        private void LoadSettings()
        {
            try
            {
                if (!File.Exists(SettingsPath))
                    return;
                int[] values;
                int lastShape = LoadShapeLine(shape.SelectedIndex, out values);
                if (lastShape >= 0)
                    shape.SelectedIndex = lastShape;
                // Fall back to per-shape values for the currently selected shape.
                ApplyShapeValues(shape.SelectedIndex);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (FormatException) { }
            catch (OverflowException) { }
        }

        // Read this shape's remembered parameters from the per-shape settings block.
        private void ApplyShapeValues(int shapeIndex)
        {
            int[] values;
            LoadShapeLine(shapeIndex, out values);
            if (values == null)
                return;
            direction.SelectedIndex = Math.Min(direction.Items.Count - 1, Math.Max(0, values[0]));
            speed.Value = ClampSlider(speed, values[1]);
            size.Value = ClampSlider(size, values[2]);
            tilt.Value = ClampSlider(tilt, values[3]);
            horizontal.Value = ClampSlider(horizontal, values[4]);
            vertical.Value = ClampSlider(vertical, values[5]);
            rotationMode.SelectedIndex = Math.Min(rotationMode.Items.Count - 1, Math.Max(0, values[6]));
            UpdateTiltEnabled();
        }

        private static int ClampSlider(TrackBar bar, int value)
        {
            return Math.Min(bar.Maximum, Math.Max(bar.Minimum, value));
        }

        private static string UiPath { get { return Path.Combine(OrbitSession.StateDirectory, "Ui.txt"); } }

        // Tiny key=value store for UI prefs (theme index, opacity).
        private static string Persisted(string key)
        {
            try
            {
                if (!File.Exists(UiPath)) return null;
                foreach (var line in File.ReadAllLines(UiPath))
                {
                    int eq = line.IndexOf('=');
                    if (eq > 0 && line.Substring(0, eq).Trim() == key)
                        return line.Substring(eq + 1).Trim();
                }
            }
            catch { }
            return null;
        }

        private void PersistUi(string key, string value)
        {
            try
            {
                Directory.CreateDirectory(OrbitSession.StateDirectory);
                var lines = new List<string>();
                if (File.Exists(UiPath))
                    foreach (var line in File.ReadAllLines(UiPath))
                    {
                        int eq = line.IndexOf('=');
                        if (eq > 0 && line.Substring(0, eq).Trim() == key)
                            lines.Add(key + "=" + value);
                        else
                            lines.Add(line);
                    }
                else
                    lines.Add(key + "=" + value);
                File.WriteAllLines(UiPath, lines.ToArray());
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private void SaveSettings()
        {
            try
            {
                Directory.CreateDirectory(OrbitSession.StateDirectory);
                var all = ReadAllShapeLines();
                // Keep one line per shape; update the current shape's line.
                int idx = shape.SelectedIndex;
                int[] line =
                {
                    direction.SelectedIndex, speed.Value, size.Value,
                    tilt.Value, horizontal.Value, vertical.Value, rotationMode.SelectedIndex
                };
                while (all.Count <= idx)
                    all.Add(null);
                all[idx] = line;
                var writer = new List<string>();
                foreach (var l in all)
                    writer.Add(l == null ? "" : String.Join(",", l));
                File.WriteAllLines(SettingsPath, writer.ToArray());
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private void SaveSourceSettings()
        {
            try
            {
                Directory.CreateDirectory(OrbitSession.StateDirectory);
                // Line 1: version tag "2". One line per source entry: "mode|folder".
                // Then the checked manual icons (as before, used by the manual overlay).
                var lines = new List<string> { "2" };
                foreach (var s in sources)
                    lines.Add(s.Mode + "|" + (s.Folder ?? ""));
                foreach (var icon in SelectedManualIcons())
                    lines.Add(icon);
                File.WriteAllLines(SourceSettingsPath, lines.ToArray());
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private void LoadSourceSettings()
        {
            try
            {
                if (!File.Exists(SourceSettingsPath))
                    return;
                var lines = File.ReadAllLines(SourceSettingsPath);
                sources.Clear();
                int i = 0;
                // New format: lines[0] == "2", then "mode|folder" entries, then icon paths.
                if (lines.Length >= 1 && lines[0].Trim() == "2")
                {
                    i = 1;
                    while (i < lines.Length)
                    {
                        var entry = lines[i].Trim();
                        int sep = entry.IndexOf('|');
                        if (sep <= 0)
                            break; // reached the icon section
                        int m;
                        if (!int.TryParse(entry.Substring(0, sep).Trim(), out m))
                            m = 0;
                        string folder = entry.Substring(sep + 1);
                        sources.Add(new SourceEntry(folder, m));
                        i++;
                    }
                }
                else
                {
                    // Legacy single-source format: lines[0]=mode, lines[1]=folder.
                    int mode;
                    if (lines.Length >= 1 && int.TryParse(lines[0], out mode) && mode >= 0 && mode < sourceMode.Items.Count)
                        sources.Add(new SourceEntry("", mode));
                    if (lines.Length >= 2)
                        sources[0].Folder = lines[1].Trim();
                }
                if (sources.Count == 0)
                    sources.Add(new SourceEntry("", 0));

                // Keep the legacy single-source UI fields in sync with the first entry.
                SyncFirstSource();

                // Remaining lines are the checked manual icons (shared list).
                for (; i < lines.Length; i++)
                {
                    var p = lines[i].Trim();
                    if (p.Length > 0)
                    {
                        if (manualList != null)
                            manualList.Items.Add(p, File.Exists(p));
                        manualIcons.Add(p);
                    }
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (FormatException) { }
        }

        // Mirror entry[0] into the legacy folderBox / sourceMode / selectedFolder fields.
        private void SyncFirstSource()
        {
            var s = sources[0];
            selectedFolder = String.IsNullOrEmpty(s.Folder) ? null : s.Folder;
            if (folderBox != null)
                folderBox.Text = String.IsNullOrEmpty(s.Folder) ? "（默认：桌面）" : s.Folder;
            if (sourceMode != null)
                sourceMode.SelectedIndex = s.Mode;
        }

        private static List<int[]> ReadAllShapeLines()
        {
            var result = new List<int[]>();
            try
            {
                if (File.Exists(SettingsPath))
                {
                    foreach (var text in File.ReadAllLines(SettingsPath))
                    {
                        var raw = text.Trim();
                        if (raw.Length == 0)
                        {
                            result.Add(null);
                            continue;
                        }
                        var parts = raw.Split(',').Select(Int32.Parse).ToArray();
                        result.Add(parts.Length == 7 ? parts : null);
                    }
                }
            }
            catch { }
            return result;
        }

        private static int LoadShapeLine(int shapeIndex, out int[] values)
        {
            values = null;
            var lines = ReadAllShapeLines();
            int lastShape = -1;
            for (int i = 0; i < lines.Count; i++)
                if (lines[i] != null)
                    lastShape = i;
            if (shapeIndex < lines.Count && lines[shapeIndex] != null)
                values = lines[shapeIndex];
            else if (lastShape >= 0 && lines[lastShape] != null)
                values = lines[lastShape];
            return lastShape;
        }

        private void ToggleAutoStart()
        {
            try
            {
                AutoStart.SetEnabled(autoStart.Checked);
                autoStart.Text = autoStart.Checked ? "已开启" : "关闭";
                status.Text = autoStart.Checked ? "已开启开机自启动。" : "已关闭开机自启动。";
            }
            catch (Exception error)
            {
                autoStart.Checked = false;
                autoStart.Text = "关闭";
                status.Text = "开机自启设置失败：" + error.Message;
            }
        }

        // Empty string means "the desktop" (default source).
        private string CurrentFolder()
        {
            return String.IsNullOrEmpty(selectedFolder) ? "" : selectedFolder;
        }

        private IEnumerable<string> SelectedManualIcons()
        {
            if (manualList == null)
                yield break;
            foreach (int index in manualList.CheckedIndices)
            {
                var item = manualList.Items[index];
                string path = item == null ? null : item.ToString();
                if (!String.IsNullOrEmpty(path))
                    yield return path;
            }
        }

        // Multi-source panel: an unlimited list of source entries, each a folder
        // ("" = desktop) with its own 来源模式 (0 自动 / 1 手动). Icons are unioned
        // across all entries (deduped by full path; a 手动 entry's checked items win).
        private void BuildSourcePanel()
        {
            sourcePanel = new Panel
            {
                Dock = DockStyle.Fill, BackColor = Surface,
                Padding = new Padding(12, 6, 12, 6)
            };
            var header = new Label
            {
                Text = "来源（可添加多个；每个来源各自独立 自动/手动）",
                Dock = DockStyle.Top, Height = 22, ForeColor = Muted,
                Font = new Font("Microsoft YaHei UI", 9F, FontStyle.Bold),
                TextAlign = ContentAlignment.MiddleLeft
            };
            var add = new Button
            {
                Text = "＋ 添加来源", Dock = DockStyle.Top, Height = 30, Margin = new Padding(0, 4, 0, 4),
                FlatStyle = FlatStyle.Flat, BackColor = CardColor, ForeColor = Accent,
                UseVisualStyleBackColor = false
            };
            add.FlatAppearance.BorderColor = Color.FromArgb(213, 222, 234);
            add.Click += (s, e) => AddSourceEntry();

            sourceRowsHost = new Panel { Dock = DockStyle.Fill, BackColor = CardColor };
            sourcePanel.Controls.Add(sourceRowsHost);
            sourcePanel.Controls.Add(add);
            sourcePanel.Controls.Add(header);
            RefreshSourceRows();
        }

        private void AddSourceEntry()
        {
            sources.Add(new SourceEntry("", 0)); // default: desktop, auto
            SaveSourceSettings();
            RefreshSourceRows();
        }

        private void RefreshSourceRows()
        {
            sourceRowsHost.Controls.Clear();
            var layout = new TableLayoutPanel
            {
                Dock = DockStyle.Fill, ColumnCount = 4, BackColor = CardColor,
                AutoScroll = true
            };
            // Column widths sized for CJK + 150% DPI so 选择…/自动识别/手动指定 never clip.
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 88));
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 118));
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 40));

            for (int i = 0; i < sources.Count; i++)
            {
                var s = sources[i];
                layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 36));
                var pick = new Button
                {
                    Text = "选择…", Dock = DockStyle.Fill, Margin = new Padding(0, 2, 6, 2),
                    FlatStyle = FlatStyle.Flat, BackColor = CardColor, ForeColor = Ink,
                    UseVisualStyleBackColor = false
                };
                pick.FlatAppearance.BorderColor = CardBorder();
                pick.Click += (a, b) => PickSourceFolder(i, pick);

                var label = new Label
                {
                    Text = String.IsNullOrEmpty(s.Folder) ? "（桌面）" : s.Folder,
                    Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft,
                    AutoEllipsis = true, Margin = new Padding(0, 2, 4, 2), ForeColor = Ink
                };
                var mode = new ComboBox
                {
                    DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill,
                    Margin = new Padding(0, 2, 4, 2)
                };
                mode.Items.Add("自动识别");
                mode.Items.Add("手动指定");
                mode.Items.Add("自动+手动");
                // Guard: a stale Source.txt could hold an out-of-range mode; clamp so
                // startup never throws ArgumentOutOfRange and dies on launch.
                mode.SelectedIndex = Math.Max(0, Math.Min(s.Mode, mode.Items.Count - 1));
                mode.SelectedIndexChanged += (a, b) =>
                {
                    s.Mode = mode.SelectedIndex;
                    SaveSourceSettings();
                };
                var remove = new Button
                {
                    Text = "✕", Dock = DockStyle.Fill, Margin = new Padding(0, 2, 0, 2),
                    FlatStyle = FlatStyle.Flat, BackColor = CardColor, ForeColor = Muted,
                    UseVisualStyleBackColor = false
                };
                remove.FlatAppearance.BorderColor = CardBorder();
                int idx = i;
                remove.Click += (a, b) =>
                {
                    if (sources.Count > 1 && idx < sources.Count)
                    {
                        sources.RemoveAt(idx);
                        SaveSourceSettings();
                        RefreshSourceRows();
                    }
                };
                layout.Controls.Add(pick, 0, i);
                layout.Controls.Add(label, 1, i);
                layout.Controls.Add(mode, 2, i);
                layout.Controls.Add(remove, 3, i);
            }
            sourceRowsHost.Controls.Add(layout);
            // Newly added rows are not in RecolorTree's initial pass; re-tint the whole tree
            // so dynamically created rows pick up the active theme colors.
            ApplyTheme();
        }

        private void PickSourceFolder(int index, Button pick)
        {
            using (var dlg = new FolderBrowserDialog { Description = "选择要作为来源的文件夹" })
            {
                if (dlg.ShowDialog(this) != DialogResult.OK)
                    return;
                if (index >= 0 && index < sources.Count)
                {
                    sources[index].Folder = dlg.SelectedPath;
                    SaveSourceSettings();
                    RefreshSourceRows();
                }
            }
        }

        // Union of all 手动 source entries' checked icons, deduped by full path.
        // (Manual entries take priority: their checked icons are what orbit.)
        private IEnumerable<string> AllManualIcons()
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var result = new List<string>();
            foreach (var icon in SelectedManualIcons())
            {
                if (seen.Add(icon))
                    result.Add(icon);
            }
            return result;
        }

        private void BuildManualPanel()
        {
            manualPanel = new Panel { Dock = DockStyle.Fill, Visible = false, BackColor = Surface };
            var header = new Label
            {
                Text = "手动指定图标（勾选要纳入轨道的）", Dock = DockStyle.Top,
                Height = 24, ForeColor = Muted, TextAlign = ContentAlignment.MiddleLeft,
                Font = new Font("Microsoft YaHei UI", 9F, FontStyle.Bold)
            };
            // Buttons: 3 equal columns, each wide enough for its label.
            var bar = new TableLayoutPanel
            {
                Dock = DockStyle.Top, ColumnCount = 3, RowCount = 2,
                Margin = new Padding(0, 4, 0, 4), Padding = new Padding(2)
            };
            // 3 equal-width columns; button row is tall enough for CJK glyphs so text never clips.
            bar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F / 3F));
            bar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F / 3F));
            bar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F / 3F));
            bar.RowStyles.Add(new RowStyle(SizeType.Absolute, 40));
            bar.RowStyles.Add(new RowStyle(SizeType.Absolute, 28));
            var scanBtn = MakeBarButton("从文件夹扫描", ScanFolderToManual);
            var progBtn = MakeBarButton("添加程序", AddProgramToManual);
            var imgBtn = MakeBarButton("添加图片", AddImageToManual);
            bar.Controls.Add(scanBtn);
            bar.Controls.Add(progBtn);
            bar.Controls.Add(imgBtn);
            placeToDesktop = new CheckBox
            {
                Text = "把选中项放到桌面（可撤销）", Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleLeft, Margin = new Padding(8, 2, 0, 0),
                ForeColor = Muted, AutoSize = false
            };
            bar.Controls.Add(placeToDesktop, 0, 1);
            bar.SetColumnSpan(placeToDesktop, 3);
            placeToDesktop.CheckedChanged += (sender, args) => SaveSourceSettings();
            manualList = new CheckedListBox
            {
                Dock = DockStyle.Fill, CheckOnClick = true, MultiColumn = false, BorderStyle = BorderStyle.None,
                BackColor = CardColor, ForeColor = Ink,
                Font = new Font("Microsoft YaHei UI", 9F)
            };
            // 全选 / 全不选 for the recognized+manual icon list.
            var selectAllBar = new TableLayoutPanel
            {
                Dock = DockStyle.Top, ColumnCount = 2, RowCount = 1,
                Margin = new Padding(0, 2, 0, 2), Padding = new Padding(2)
            };
            selectAllBar.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 72));
            selectAllBar.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 72));
            var selectAll = MakeBarButton("全选", null);
            selectAll.Click += (s, e) =>
            {
                for (int i = 0; i < manualList.Items.Count; i++)
                    manualList.SetItemChecked(i, true);
                SaveSourceSettings();
            };
            var selectNone = MakeBarButton("全不选", null);
            selectNone.Click += (s, e) =>
            {
                for (int i = 0; i < manualList.Items.Count; i++)
                    manualList.SetItemChecked(i, false);
                SaveSourceSettings();
            };
            selectAllBar.Controls.Add(selectAll);
            selectAllBar.Controls.Add(selectNone);
            listHost = new Panel { Dock = DockStyle.Fill, Padding = new Padding(8, 2, 8, 8), BackColor = CardColor };
            listHost.Controls.Add(manualList);
            // Dock ordering matters: add Fill LAST, then Top from bottom up.
            manualPanel.Controls.Add(listHost);   // Fill (added first = fills remainder)
            manualPanel.Controls.Add(selectAllBar); // Top
            manualPanel.Controls.Add(bar);        // Top
            manualPanel.Controls.Add(header);     // Top
        }

        // iOS/macOS feel: rounded corners + hover lightens + press darkens + tiny shrink.
        // Works on a freshly-built button; RecolorTree still overwrites base colors later.
        private static Region MakeRoundedRegion(Control c, int radius)
        {
            var path = new System.Drawing.Drawing2D.GraphicsPath();
            int w = c.Width, h = c.Height;
            int d = radius * 2;
            path.AddArc(0, 0, d, d, 180, 90);
            path.AddArc(w - d, 0, d, d, 270, 90);
            path.AddArc(w - d, h - d, d, d, 0, 90);
            path.AddArc(0, h - d, d, d, 90, 90);
            path.CloseFigure();
            return new Region(path);
        }

        private static void PolishButton(Button b)
        {

            b.MouseEnter += (s, e) =>
            {
                if (b.FlatAppearance.BorderColor != Color.Transparent)
                    b.FlatAppearance.BorderColor = Color.FromArgb(98, 165, 255);
            };
            b.MouseLeave += (s, e) =>
            {
                if (b.BackColor != Accent)
                    b.FlatAppearance.BorderColor = CardBorder();
            };
            b.MouseDown += (s, e) => { b.FlatAppearance.BorderSize = 2; b.Cursor = Cursors.Hand; };
            b.MouseUp += (s, e) => { b.FlatAppearance.BorderSize = 1; b.Cursor = Cursors.Default; };
            b.Region = MakeRoundedRegion(b, 6);
            b.SizeChanged += (s, e) => { if (b.Region != null) b.Region.Dispose(); b.Region = MakeRoundedRegion(b, 6); };
        }
        private Button MakeBarButton(string text, Action action)
        {
            var b = new Button
            {
                Text = text, Dock = DockStyle.Fill, Margin = new Padding(0, 0, 6, 0),
                FlatStyle = FlatStyle.Flat, BackColor = CardColor, ForeColor = Ink,
                UseVisualStyleBackColor = false
            };
            b.FlatAppearance.BorderColor = Color.FromArgb(213, 222, 234);
            PolishButton(b);
            if (action != null)
                b.Click += (sender, args) => action();
            return b;
        }

        private void ScanFolderToManual()
        {
            string folder = selectedFolder;
            if (String.IsNullOrEmpty(folder) || !Directory.Exists(folder))
            {
                using (var dlg = new FolderBrowserDialog { Description = "选择要扫描图标的文件夹" })
                {
                    if (dlg.ShowDialog(this) != DialogResult.OK)
                        return;
                    folder = dlg.SelectedPath;
                }
                selectedFolder = folder;
                folderBox.Text = folder;
            }
            try
            {
                foreach (var f in Directory.GetFiles(folder, "*.lnk"))
                    manualList.Items.Add(f, false);
                foreach (var f in Directory.GetFiles(folder, "*.exe"))
                    manualList.Items.Add(f, false);
            }
            catch (Exception error)
            {
                status.Text = "扫描失败：" + error.Message;
                return;
            }
            SaveSourceSettings();
        }

        private void AddProgramToManual()
        {
            using (var dlg = new OpenFileDialog
            {
                Title = "选择要纳入轨道的程序",
                Filter = "程序 (*.exe)|*.exe|所有文件|*.*"
            })
            {
                if (dlg.ShowDialog(this) == DialogResult.OK)
                    manualList.Items.Add(dlg.FileName, true);
            }
            SaveSourceSettings();
        }

        private void AddImageToManual()
        {
            using (var dlg = new OpenFileDialog
            {
                Title = "选择要贴的图标图片",
                Filter = "图标/图片|*.ico;*.png;*.bmp;*.jpg;*.jpeg|所有文件|*.*"
            })
            {
                if (dlg.ShowDialog(this) == DialogResult.OK)
                    manualList.Items.Add(dlg.FileName, true);
            }
            SaveSourceSettings();
        }

        private void UpdateManualVisibility()
        {
            if (manualPanel == null)
                return;
            bool manual = sourceMode.SelectedIndex == 1 || sourceMode.SelectedIndex == 2; // both "手动" and "自动+手动" need the manual panel
            manualPanel.Visible = manual;
        }

        private static void AddLabel(TableLayoutPanel parent, int row, string caption)
        {
            parent.Controls.Add(new Label
            {
                Text = caption, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, Margin = Padding.Empty,
                AutoEllipsis = true
            }, 0, row);
        }

        private static CheckBox AddCheckbox(TableLayoutPanel parent, int row, string caption)
        {
            AddLabel(parent, row, caption);
            var box = new CheckBox
            {
                Text = "关闭", AutoSize = true, AccessibleName = caption,
                Anchor = AnchorStyles.Left | AnchorStyles.Right, Margin = Padding.Empty,
                TextAlign = ContentAlignment.MiddleLeft
            };
            box.CheckedChanged += (sender, args) =>
                box.Text = box.Checked ? "已开启" : "关闭";
            parent.Controls.Add(box, 1, row);
            return box;
        }

        private TextBox AddFolderPicker(TableLayoutPanel parent, int row)
        {
            AddLabel(parent, row, "来源文件夹");
            var box = new TextBox
            {
                Text = "（默认：桌面）", AccessibleName = "来源文件夹",
                Anchor = AnchorStyles.Left | AnchorStyles.Right, Margin = new Padding(0, 0, 6, 0),
                ReadOnly = true, BackColor = CardColor, Cursor = Cursors.Arrow
            };
            var pick = new Button
            {
                Text = "选择…", Dock = DockStyle.Fill, Margin = new Padding(0, 0, 0, 0),
                Width = 78, FlatStyle = FlatStyle.Flat, BackColor = CardColor,
                ForeColor = Ink, UseVisualStyleBackColor = false
            };
            pick.FlatAppearance.BorderColor = Color.FromArgb(213, 222, 234);
            pick.Click += (sender, args) => PickFolder(box);
            parent.Controls.Add(box, 1, row);
            parent.Controls.Add(pick, 2, row);
            return box;
        }

        private void PickFolder(TextBox box)
        {
            using (var dlg = new FolderBrowserDialog { Description = "选择要驱动图标的文件夹" })
            {
                if (dlg.ShowDialog(this) != DialogResult.OK)
                    return;
                selectedFolder = dlg.SelectedPath;
                box.Text = selectedFolder;
                if (sources.Count > 0)
                    sources[0].Folder = dlg.SelectedPath;
                status.Text = "已选择来源：" + selectedFolder;
                SaveSourceSettings();
            }
        }

        private static ComboBox AddChoice(TableLayoutPanel parent, int row, string caption, params string[] choices)
        {
            AddLabel(parent, row, caption);
            var choice = new ComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDownList, AccessibleName = caption, Width = 188,
                Anchor = AnchorStyles.Left, Margin = Padding.Empty
            };
            choice.Items.AddRange(choices);
            choice.SelectedIndex = 0;
            parent.Controls.Add(choice, 1, row);
            return choice;
        }

        private static TrackBar AddSlider(TableLayoutPanel parent, int row, string caption,
            int minimum, int maximum, int value, string unit)
        {
            AddLabel(parent, row, caption);
            var slider = new TrackBar
            {
                Minimum = minimum, Maximum = maximum, Value = value, AccessibleName = caption,
                TickStyle = TickStyle.None, AutoSize = false, Height = 24,
                Anchor = AnchorStyles.Left | AnchorStyles.Right, Margin = Padding.Empty,
                BackColor = CardColor, LargeChange = Math.Max(2, (maximum - minimum) / 10)
            };
            var number = new Label
            {
                Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleRight,
                Text = value + unit, Margin = new Padding(0, 0, 5, 0), ForeColor = Muted
            };
            slider.ValueChanged += (sender, args) => number.Text = slider.Value + unit;
            parent.Controls.Add(slider, 1, row);
            parent.Controls.Add(number, 2, row);
            return slider;
        }

        private static Button AddButton(TableLayoutPanel parent, int col, string caption, bool primary, Action action)
        {
            var button = new Button
            {
                Text = caption, Dock = DockStyle.Fill, Margin = new Padding(0, 3, col == 2 ? 0 : 8, 4),
                FlatStyle = FlatStyle.Flat, BackColor = primary ? Accent : Color.White,
                ForeColor = primary ? Color.White : Ink, UseVisualStyleBackColor = false
            };
            button.FlatAppearance.BorderColor = primary ? Accent : Color.FromArgb(213, 222, 234);
            PolishButton(button);
            button.Click += (sender, args) => action();
            parent.Controls.Add(button, col, 0);
            return button;
        }
    }

    // One source-folder entry. Folder "" means the default desktop. Mode 0 = 自动识别,
    // 1 = 手动指定. Multiple entries are combined into a single orbit.
    internal sealed class SourceEntry
    {
        internal string Folder = "";
        internal int Mode = 0;
        internal SourceEntry() { }
        internal SourceEntry(string folder, int mode) { Folder = folder ?? ""; Mode = mode; }
    }
}
