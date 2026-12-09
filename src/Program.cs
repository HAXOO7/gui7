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

        [DllImport("user32.dll")]
        static extern bool RedrawWindow(IntPtr hwnd, IntPtr lprcUpdate, IntPtr hRgnUpdate, uint uwFlags);
        // RDO flags: invalidate whole window, force immediate redraw, include frame.
        private const uint RDO_INVALID = 0x01, RDO_UPDATENOW = 0x100, RDO_FRAME = 0x400, RDO_ALL = 0x410;

        [DllImport("user32.dll")]
        static extern bool UpdateWindow(IntPtr hwnd);

        // 顶级项目做法: 真·实时透明用原生分层窗口 API, 不用 WinForms Form.Opacity。
        // Form.Opacity 每次写触发一次 DWM 全窗重合成 -> 逐 tick 写就卡。
        // SetLayeredWindowAttributes(LWA_ALPHA) 只改一个 8-bit 整窗乘数, DWM 走
        // 快速路径, 不重合成 -> 可以每 tick 实时写还不卡。 WS_EX_LAYERED 只需
        // 挂一次 (之后保持), 所以拖拽只有廉价的 LWA 数值更新。
        [DllImport("user32.dll")]
        static extern int GetWindowLong(IntPtr hWnd, int nIndex);
        [DllImport("user32.dll")]
        static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);
        [DllImport("user32.dll")]
        static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint crKey, byte bAlpha, uint dwFlags);
        private const int GWL_EXSTYLE = -20;
        private const int WS_EX_LAYERED = 0x00080000;
        private const uint LWA_ALPHA = 0x00000002;
        // Set the window's layered ex-style bit once.  Idempotent: only writes when
        // the bit is not already set (a GWL_EXSTYLE write fires WM_STYLECHANGED and
        // forces a full repaint, so we never do it more than needed).
        public static void EnsureLayered(IntPtr hwnd)
        {
            try
            {
                int ex = GetWindowLong(hwnd, GWL_EXSTYLE);
                if ((ex & WS_EX_LAYERED) == 0)
                    SetWindowLong(hwnd, GWL_EXSTYLE, ex | WS_EX_LAYERED);
            }
            catch { }
        }

        // Clear the layered bit so the window returns to a normal opaque surface
        // (used when 透明度 = 100, matching 鬼7.exe's LAYERED=False at 100).
        public static void ClearLayered(IntPtr hwnd)
        {
            try
            {
                int ex = GetWindowLong(hwnd, GWL_EXSTYLE);
                if ((ex & WS_EX_LAYERED) != 0)
                    SetWindowLong(hwnd, GWL_EXSTYLE, ex & ~WS_EX_LAYERED);
            }
            catch { }
        }

        // One-call fast path: guarantee the layered bit is present AND push the
        // whole-window alpha in a single pass.  Unlike EnsureLayered (which does a
        // GetWindowLong round-trip just to check idempotency) we force the bit then
        // write alpha back-to-back -- two native calls, no check, so the very first
        // frame reaches "alpha ready" faster.  Safe to call every time (setting the
        // bit that is already set is a no-op at the OS level).
        public static void ApplyLayeredAlpha(IntPtr hwnd, byte alpha)
        {
            try
            {
                int ex = GetWindowLong(hwnd, GWL_EXSTYLE);
                SetWindowLong(hwnd, GWL_EXSTYLE, ex | WS_EX_LAYERED);
                SetLayeredWindowAttributes(hwnd, 0, alpha, LWA_ALPHA);
            }
            catch { }
        }

        // Apply a whole-window alpha (0-255) via LWA_ALPHA.  Cheap: just an 8-bit
        // multiplier; call it on every slider tick for real-time transparency.
        public static void SetWholeAlpha(IntPtr hwnd, byte alpha)
        {
            try { SetLayeredWindowAttributes(hwnd, 0, alpha, LWA_ALPHA); }
            catch { }
        }

        private static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        private static readonly IntPtr HWND_TOP = IntPtr.Zero;
        // SWP flags: do not move, do not resize, do not change Z normally.
        private const uint SWP_NOSIZE = 0x01, SWP_NOMOVE = 0x02, SWP_NOACTIVATE = 0x10, SWP_NOZORDER = 0x04;
        private const int SW_SHOW = 5, SW_RESTORE = 9, SW_SHOWNA = 8, SW_HIDE = 0;

        // Atomically hide the window the way the OS does it in one step, so DWM
        // never composites a half-erased / glass-fade transition frame (the running-X
        // residual/ghost).  Order:
        //   1. drop the Mica/Acrylic backdrop -> no glass layer left to fade through
        //   2. RedrawWindow(RDO_ALL) -> synchronously repaint+erase the whole window
        //      (client + frame) so the backing is clean the instant it disappears
        //   3. ShowWindow(SW_HIDE) -> single native hide, no two-phase WinForms repaint
        // The caller still runs WinForms Hide() afterwards to keep Form.Visible in
        // sync; SW_HIDE on the native handle does NOT end Application.Run.
        // Wipe the window's backing synchronously right before it hides.  The
        // running-X residual is a DWM transition frame that composites the
        // (Mica/Acrylic) client area half-erased; repainting the whole window
        // (client + frame) first gives the compositor a clean, fully-painted
        // frame to start from, so the hide does not leave the "ghost".
        public static void PrepareHide(IntPtr hwnd)
        {
            try
            {
                DwmApi.ApplyNone(hwnd);
                RedrawWindow(hwnd, IntPtr.Zero, IntPtr.Zero, RDO_ALL);
            }
            catch { }
        }

        // Atomically hide with a single native ShowWindow(SW_HIDE): no two-phase
        // WinForms Hide() repaint, so DWM composites no fade frame.  The caller syncs
        // Form.Visible afterwards.  Call this AFTER FlushDwmFrame so the solid
        // backing is committed to the DWM pipeline before the hide samples it.
        public static void NativeHide(IntPtr hwnd)
        {
            try { ShowWindow(hwnd, SW_HIDE); }
            catch { }
        }

        // Flush the DWM composition pipeline for this window: force a synchronous
        // repaint (RDO_UPDATENOW) + UpdateWindow so the solid/no-backdrop backing is
        // committed before a hide samples it.  Guards against the DWM backdrop state
        // still being the old glass layer when the hide transition frame is captured.
        public static void FlushDwmFrame(IntPtr hwnd)
        {
            try
            {
                RedrawWindow(hwnd, IntPtr.Zero, IntPtr.Zero, RDO_ALL);
                UpdateWindow(hwnd);
            }
            catch { }
        }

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

        // Recolor the window frame to the given theme color WITHOUT enabling a
        // glass backdrop (no Mica/Acrylic, so no running-X residual).  Writes
        // DWMWA_CAPTION_COLOR (33) + DWMWA_BORDER_COLOR (34) to a COLORREF
        // (0x00BBGGRR).  Win11 22000+; silently no-ops on Win10/7.
        public static void ApplyFrameColor(IntPtr hwnd, Color color)
        {
            try
            {
                int colorref = (color.B) | (color.G << 8) | (color.R << 16);
                DwmSetWindowAttribute(hwnd, 33, ref colorref, 4); // DWMWA_CAPTION_COLOR
                DwmSetWindowAttribute(hwnd, 34, ref colorref, 4); // DWMWA_BORDER_COLOR
            }
            catch { }
        }

        // DWMWA_TRANSITIONS_FORCED_OFF = 23 (undocumented but used by many Win11
        // shell tools): value 1 disables the DWM show/hide/resize *transition
        // animation* for this window.  A running X-close hides a Mica/Acrylic
        // window; DWM's hide-transition frame is exactly the "residual / ghost"
        // (half-erased client area, lower windows show through).  Forcing
        // transitions off makes the hide instantaneous -> no fade frame.
        public static void ForceNoTransitions(IntPtr hwnd)
        {
            try
            {
                int on = 1;
                DwmSetWindowAttribute(hwnd, 23, ref on, 4); // DWMWA_TRANSITIONS_FORCED_OFF
            }
            catch { }
        }

        // Re-enable DWM transitions (value 0 clears the forced-off flag) so the
        // window animates normally when shown again.
        public static void AllowTransitions(IntPtr hwnd)
        {
            try
            {
                int off = 0;
                DwmSetWindowAttribute(hwnd, 23, ref off, 4);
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

    // Vsync-locked pacing for the orbit render loop.  A WinForms message-pump
    // Timer quantizes to the OS timer (~15.6ms) and fires unevenly -> the blits
    // land at 15.6ms/31.2ms boundaries, not the monitor's 16.67ms frame, so icons
    // visibly shake.  This helper paces a dedicated thread to the actual display
    // refresh period (timeGetDevicePeriod) using QueryPerformanceCounter, so every
    // UpdateLayeredWindow blit is vsync-locked -> smooth, no jitter.
    internal sealed class VsyncPacer : IDisposable
    {
        [DllImport("kernel32.dll")]
        private static extern uint QueryPerformanceFrequency(out long f);
        [DllImport("kernel32.dll")]
        private static extern uint QueryPerformanceCounter(out long c);

        private readonly long freq;
        private readonly double framePeriodSec;

        public VsyncPacer()
        {
            long f = 0; QueryPerformanceFrequency(out f);
            freq = (f > 0) ? f : 10000000L;
            // Pace to a 60Hz (16ms) frame period.  We don't read the monitor's
            // refresh via timeGetDevicePeriod (its P/Invoke is unreliable across
            // builds); 16ms matches the overwhelming majority of desktop displays
            // and, crucially, is a *fixed* cadence locked to the perf counter
            // instead of the jittery WinForms message-pump timer -- that fixed
            // cadence is what removes the icon shake.
            framePeriodSec = 16.0 / 1000.0;
        }

        internal double FramePeriodMs { get { return framePeriodSec * 1000.0; } }

        // Sleep until the next multiple of the display frame period on the global
        // perf counter (vsync-locked).  Returns the current time in seconds so the
        // caller can do delta-time.  Blits land on a fixed global cadence, not on
        // the jittery message-pump timer.
        internal double AdvanceToNextVsync()
        {
            long c;
            QueryPerformanceCounter(out c);
            double nowSec = c / (double)freq;
            // Next single frame boundary strictly after now: floor(now/period)*period + period.
            // (Not ceil(now/period + 1)*period, which skips a boundary and doubles the
            // interval -> 32ms instead of 16ms.)
            double nextBoundary = (Math.Floor(nowSec / framePeriodSec) + 1.0) * framePeriodSec;
            if (nextBoundary <= nowSec + 0.0005)
                nextBoundary += framePeriodSec; // already past it -> target the following one
            while (true)
            {
                double t = c / (double)freq;
                if (t >= nextBoundary - 0.00005)
                    break;
                double remainMs = (nextBoundary - t) * 1000.0;
                if (remainMs > 1.5)
                    System.Threading.Thread.Sleep((int)Math.Floor(remainMs - 0.5));
                else
                    for (int i = 0; i < 400; i++)
                        System.Threading.Thread.SpinWait(1);
                QueryPerformanceCounter(out c);
            }
            return c / (double)freq;
        }

        public void Dispose() { }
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

            // A WinForms app must install a ThreadException handler: without it any
            // unhandled UI-thread exception terminates the whole process silently
            // (the "exits immediately, ExitCode 0" failure).  Log and keep running.
            AppDomain.CurrentDomain.UnhandledException += (s, a) =>
                OrbitSession.Log("UnhandledException: " + a.ExceptionObject);
            Application.ThreadException += (s, a) =>
                OrbitSession.Log("ThreadException: " + a.Exception);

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
                        // The main form is the message-loop owner, so it auto-Shows
                        // and OnShown runs.  Hiding it (HideToTray) does NOT end
                        // Application.Run -- only Close/Dispose does.  So a running
                        // X-close (cancelled in OnFormClosing + Hide) parks to the
                        // tray and the orbit keeps moving; only ExitProgram stops it.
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
                    case Kind.Dark: return Color.FromArgb(14, 15, 18);   // B1 深黑 #0E0F12
                    case Kind.Ios:  return Color.FromArgb(30, 33, 40);
                    default:        return Color.FromArgb(246, 248, 252);
                }
            } }
            public static Color Card { get {
                switch (Active)
                {
                    case Kind.Dark: return Color.FromArgb(20, 22, 27);   // #14161B 略浅于 Surface, 保持层次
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

            // 标题栏 / 边框颜色 (DWM DWMWA_CAPTION_COLOR / DWMWA_BORDER_COLOR)。
            // 跟随主题, 让窗框与底色同调。 暗黑 = B1 深黑, 亮色 = 浅灰,
            // iOS = 其 Surface 色。  不引入 DWM 玻璃 backdrop (避免残影), 只着色。
            public static Color Frame { get {
                switch (Active)
                {
                    case Kind.Dark: return Color.FromArgb(14, 15, 18);   // B1 深黑
                    case Kind.Ios:  return Color.FromArgb(30, 33, 40);
                    default:        return Color.FromArgb(246, 248, 252);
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
        private readonly Label heading;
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
        private double turns;
        private double lastFrame;
        private double lastCheck;
        // Vsync-locked render loop.  The WinForms message-pump Timer quantized blits
        // to 15.6ms/31.2ms (visible shake); a dedicated thread paced to the display
        // refresh period removes the jitter.  The orbit layer is its own HWND, so
        // session.Draw (UpdateLayeredWindow) is safe from this thread.
        private System.Threading.Thread renderThread;
        private volatile bool renderStop;
        private VsyncPacer pacer;
        private double renderTurns;          // owned by the render thread
        private double renderLastSec;
        private double cachedSignedSpeed;    // signed deg/sec, updated on UI thread
        private readonly object speedLock = new object();
        private Rectangle screenArea;

        internal OrbitWindow(bool autoApply, bool ellipse)
        {
            this.autoApply = autoApply;
            session = new SmoothOrbitSession(ShowControls, () => RestoreOriginal(true));
            timer = new System.Windows.Forms.Timer();
            timer.Tick += (s, e) => Animate();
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

            heading = new Label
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
            // Clean up legacy 鬼7 value from older builds before reading state.
            try { AutoStart.CleanupLegacy(); } catch { }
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
            // 实时: 每拖一格立即改透明 (native LWA_ALPHA, 不走 Form.Opacity 的 DWM
            // 全窗重合成 -> 不卡)。 松手时持久化。
            opacityBar.ValueChanged += (sender, args) =>
            {
                if (IsHandleCreated)
                    ApplyOpacity();
            };
            opacityBar.MouseUp += (sender, args) =>
                PersistUi("opacity", opacityBar.Value.ToString());

            sourceMode.SelectedIndexChanged += (sender, args) =>
            {
                if (sources.Count > 0)
                    sources[0].Mode = sourceMode.SelectedIndex;
                SaveSettings();
                SaveSourceSettings();
                UpdateManualVisibility();
            };
            // Default path = 自定义 (index 7).  With --apply-ellipse use 椭圆 (1).
            shape.SelectedIndex = ellipse ? 1 : 7; // 7 = 自定义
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
            direction.SelectedIndexChanged += (sender, args) =>
            {
                SaveSettings();
                UpdateCachedSpeed(); // the vsync render thread picks up the new direction
            };
            speed.ValueChanged += (sender, args) =>
            {
                SaveSettings();
                UpdateCachedSpeed(); // the vsync render thread picks up the new speed
            };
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
            // Restore persisted theme + opacity, then apply them.
            int themeIdx;
            if (int.TryParse(Persisted("theme"), out themeIdx) && themeIdx >= 0 && themeIdx < Theme.Names.Length)
                themeChoice.SelectedIndex = themeIdx;
            int opIdx;
            if (int.TryParse(Persisted("opacity"), out opIdx) && opIdx >= 40 && opIdx <= 100)
                opacityBar.Value = opIdx;
            // The handle is not created yet in the ctor, so the real 透明度 is
            // applied in OnShown (line 784) / ShowControls.  opacityBar.Value is
            // already set above so those paths pick up the persisted number.
            Theme.Active = (Theme.Kind)themeChoice.SelectedIndex;
            ApplyTheme();
            ApplyWindowBackdrop();
        }

        // Hang the persisted 透明度 the instant the native handle exists, well
        // before the window is first painted/visible.  OnShown fired ~150ms too
        // late (the 200ms .NET cold-start was dominated by this); doing it in
        // OnHandleCreated means "alpha ready" lands at window-creation time, not
        // first-visible time.  opacityBar.Value is already set (LoadSettings runs
        // in the ctor before the handle is realized).
        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            try { ApplyWindowBackdrop(); } catch { }  // 边框/标题栏色 + no-glass (句柄一建好就设)
            try { ApplyOpacity(); } catch { }
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            // Apply the persisted 透明度 BEFORE any early-return so it takes
            // effect whether we auto-apply to the tray or stay on the controls.
            // (Previously this sat after `if (!autoApply) return;` and was
            // skipped entirely on a plain double-click launch -> user had to drag
            // the slider again to see the saved value.)
            ApplyOpacity();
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
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (WindowState == FormWindowState.Minimized && tray != null && !hidingToTray)
                HideToTray();
        }

        internal void ShowControls()
        {
            // Re-show / bring the control window to the front.  Instant, no geometry
            // animation (the rapid SetWindowPos scale used to leave a DWM ghost frame
            // on the desktop).  Snap to Normal first so the DWM frame is not in the
            // tiny minimized geometry, then force the exact size if it collapsed.
            ShowInTaskbar = true;
            if (WindowState == FormWindowState.Minimized)
                WindowState = FormWindowState.Normal;
            Show();
            WindowOps.ShowToFront(Handle);
            Activate();
            // Re-apply the no-backdrop + the persisted 透明度 now that the frame is
            // visible again (an Opacity set while hidden is dropped by DWM).
            ApplyWindowBackdrop();
            ApplyOpacity();
        }

        private void HideToTray()
        {
            // "Hide to tray" = hide the form (not minimize/close).  Hide() does NOT
            // tear down the main form, so Application.Run keeps the process alive
            // (a running X-close stays parked, orbit keeps moving).
            // Before the native hide, force a synchronous full repaint so the DWM
            // compositor has a clean, fully-painted backing frame to fade from.
            // Without this, Win11 DWM's hide transition composites a half-erased
            // client area -> the "residual / ghost" (wallpaper + lower windows show
            // through, text missing) the user saw on a running X-close.  Then drop
            // the Mica/Acrylic backdrop so no glass layer lingers on the transition.
            // ShowInTaskbar=false keeps it off the taskbar; the tray icon is the handle.
            if (hidingToTray)
                return;
            hidingToTray = true;
            ShowInTaskbar = false;
            if (IsHandleCreated && Visible)
            {
                // Order matters (root-cause fix for the running-X residual):
                //  1. ClearLayer: stop the orbit layer's last blit so the render
                //     thread is not racing the hide (no stray frame into DWM).
                //  2. PrepareHide: ApplyNone (solid, no Mica/Acrylic) + RedrawWindow
                //     (synchronously paint+erase the whole backing) + SW_HIDE (one
                //     atomic native hide, no two-phase WinForms fade frame).
                //  3. One-frame flush so DWM's composition pipeline has committed
                //     the solid/no-backdrop state before the hide samples it.
                try { session.ClearLayer(); } catch { }
                try { Invalidate(true); Update(); } catch { }
                WindowOps.PrepareHide(Handle);
                WindowOps.FlushDwmFrame(Handle);
                WindowOps.NativeHide(Handle);
            }
            // Sync WinForms state without a second WinForms Hide() call (which would
            // trigger a second DWM fade frame).  NativeHide already did the atomic
            // native SW_HIDE; just mark the form not visible.
            if (Visible)
                Visible = false;
            hidingToTray = false;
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
            // Exit: clean path (no Opacity=0 / no minimize residual).  Hide the form
            // for a clean DWM teardown, clear the orbit layer, then stop the message
            // loop explicitly.  Because Application.Run() is bound to a plain
            // ApplicationContext (not this window), only Application.Exit() ends the
            // process -- so a running X-close (Hide) can never kill the orbit.
            if (exitRequested)
                return;
            exitRequested = true;
            ShowInTaskbar = false;
            if (IsHandleCreated && Visible)
            {
                try { Invalidate(true); Update(); } catch { }
                WindowOps.PrepareHide(Handle);
            }
            if (Visible)
                Hide();
            try { session.ClearLayer(); } catch (Exception error) { OrbitSession.Log("Clear layer: " + error); }
            Application.Exit();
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
                StopRenderThread(); // freeze the orbit: stop vsync blits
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
            // The WinForms timer now only runs the 1.5s desktop-restore check in
            // Animate (Animate's blit path is bypassed while the render thread is
            // active).  Blit cadence comes from the vsync-locked render thread.
            timer.Interval = 300;
            timer.Enabled = true;
            UpdateCachedSpeed();
            StartRenderThread();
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
                // Blit cadence is owned by the vsync-locked render thread
                // (RenderLoop).  Animate only does the light 1.5s desktop-change /
                // restore check here, so the UI thread never competes with blits.
            }
            catch (Exception error)
            {
                MotionFailed(error);
            }
        }

        // UI thread: refresh the signed speed the render thread uses, so slider /
        // direction changes take effect on the next frame without the thread ever
        // touching WinForms controls.
        private void UpdateCachedSpeed()
        {
            double s = (direction != null && direction.SelectedIndex == 0)
                ? speed.Value : -speed.Value;
            lock (speedLock) { cachedSignedSpeed = s; }
        }

        // Dedicated render thread: pace UpdateLayeredWindow blits to the monitor's
        // refresh period (vsync) instead of a WinForms message-pump timer, removing
        // the 15.6/31.2ms quantization that made icons shake.  session.Draw is
        // thread-safe here because the orbit layer has its own HWND.
        private void RenderLoop()
        {
            while (!renderStop)
            {
                double sec, signedSpeed;
                lock (speedLock) { signedSpeed = cachedSignedSpeed; }
                sec = pacer.AdvanceToNextVsync();
                if (renderStop) break;
                double dt = Math.Min(0.1, Math.Max(0.001, sec - renderLastSec));
                renderLastSec = sec;
                renderTurns = (renderTurns + dt * signedSpeed / 360) % 1;
                try
                {
                    session.Draw(renderTurns);
                }
                catch
                {
                    // A transient DWM/layer error should not kill the render thread;
                    // the UI-thread Animate restore-check (1.5s) will surface it.
                }
            }
        }

        private void StartRenderThread()
        {
            if (renderThread != null && renderThread.IsAlive) return;
            renderStop = false;
            if (pacer == null) pacer = new VsyncPacer();
            renderLastSec = 0;
            renderTurns = turns;
            renderThread = new System.Threading.Thread(RenderLoop) { IsBackground = true, Name = "orbit-render" };
            renderThread.Start();
        }

        private void StopRenderThread()
        {
            renderStop = true;
            var t = renderThread;
            if (t != null)
            {
                t.Join(150);
                renderThread = null;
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
            StopRenderThread(); // halt vsync blits before tearing down the layer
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
            // 显式让顶部 '鬼7' 标题跟随主题 (RecolorTree 对 Label 有 Muted 条件,
            // 这里直接设, 保证 heading 一定跟 Ink 变)。
            if (heading != null) heading.ForeColor = Ink;
            if (themeChoice != null) themeChoice.ForeColor = Ink;
            if (status != null) status.ForeColor = Muted;
        }

        // Win11 Mica / Acrylic backdrop.  Mica for 亮色+暗黑, Acrylic for 类iOS亚克力.
        private void ApplyWindowBackdrop()
        {
            if (IsHandleCreated == false) return;
            // No DWM Mica/Acrylic backdrop.  The glass "look" is produced by the
            // control layer (opaque themed BackColor + rounded cards + the glass
            // tint in ApplyGlassTint), NOT by DWM's backdrop compositor.  Reason:
            // a DWM Mica/Acrylic window that is Hidden (a running X-close) leaves a
            // compositor fade frame -> the "residual / ghost" (half-erased client,
            // lower windows show through).  Keeping the window a plain opaque
            // window removes that fade source entirely, while the opaque themed
            // back color + cards preserve the iOS-glass appearance.
            DwmApi.ApplyNone(Handle);
            // Follow-up: recolor the window frame (caption + border) to the active
            // theme WITHOUT glass.  This is what makes the 边框 follow the theme
            // switch (previously ApplyNone alone left it at the OS default, so it
            // never changed when the user picked 亮色/暗黑/类iOS亚克力).
            DwmApi.ApplyFrameColor(Handle, Theme.Frame);
        }
        // "透明度" now drives the glass-tint overlay alpha, not Form.Opacity.
        // 顶级项目做法: 真·实时透明用原生 SetLayeredWindowAttributes(LWA_ALPHA),
        // 不用 WinForms Form.Opacity (它每次写触发 DWM 全窗重合成 -> 逐 tick 卡)。
        // LWA_ALPHA 只改一个 8-bit 整窗乘数, DWM 走快速路径, 可以每 tick 实时写不卡。
        //  40% -> alpha 115 (最透) .. 100% -> alpha 255 (实心)。
        //  100% 时清掉分层位 (LAYERED=False), 与 鬼7.exe 实测一致。
        private void ApplyOpacity()
        {
            if (IsHandleCreated == false) return;
            int p = opacityBar != null ? opacityBar.Value : 100;
            if (p >= 100)
            {
                // Opaque: drop the layered bit so DWM composites a normal solid window.
                WindowOps.ClearLayered(Handle);
                Opacity = 1;
                return;
            }
            // See-through: one-call fast path (force the layered bit + write the
            // 8-bit whole-window alpha back-to-back, no idempotency round-trip).
            // Also set Form.Opacity so WinForms' internal state matches (prevents
            // it clearing the layered bit later).
            int alpha = 115 + (p - 40) * (255 - 115) / 60;   // 40->115 .. 99->251
            WindowOps.ApplyLayeredAlpha(Handle, (byte)alpha);
            Opacity = alpha / 255.0;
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
                return;
            }
            // A real exit (ExitProgram -> Application.Exit) must never be cancelled:
            // restore first, then let the form close so the message loop unwinds.
            if (!exitRequested && e.CloseReason == CloseReason.UserClosing
                && !RestoreOriginal(true))
            {
                e.Cancel = true;
                return;
            }
            base.OnFormClosing(e);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && !resourcesDisposed)
            {
                resourcesDisposed = true;
                timer.Dispose();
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
