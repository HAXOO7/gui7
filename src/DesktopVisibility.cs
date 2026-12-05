using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32.SafeHandles;

namespace DesktopOrbit
{
    internal sealed class DesktopVisibility : IDisposable
    {
        private readonly IntPtr view;
        private readonly uint owner;
        private EventWaitHandle restored;

        internal DesktopVisibility(IntPtr view)
        {
            this.view = view;
            GetWindowThreadProcessId(view, out owner);
        }

        internal void Hide()
        {
            if (!IsDesktopIconView(view, owner))
                throw new InvalidOperationException("无法识别 Windows 桌面的图标窗口。");

            string name = @"Local\DesktopOrbit.Visibility." + Guid.NewGuid().ToString("N");
            restored = new EventWaitHandle(false, EventResetMode.ManualReset, name);
            using (var ready = new EventWaitHandle(false, EventResetMode.ManualReset, name + ".Ready"))
            {
                using (Process helper = Process.Start(new ProcessStartInfo
                {
                    FileName = Application.ExecutablePath,
                    Arguments = String.Format("--watch-desktop {0} {1} {2} {3}",
                        Process.GetCurrentProcess().Id, view.ToInt64(), owner, name),
                    UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden
                }))
                {
                    if (helper == null || !ready.WaitOne(4000) || helper.HasExited)
                        throw new InvalidOperationException("无法准备桌面图标恢复进程。");
                }
            }
            ShowWindow(view, 0);
        }

        internal static void Watch(string[] args)
        {
            if (args.Length != 5)
                return;
            int appId;
            long handle;
            uint owner;
            if (!Int32.TryParse(args[1], out appId) || !Int64.TryParse(args[2], out handle)
                || !UInt32.TryParse(args[3], out owner))
                return;
            var view = new IntPtr(handle);
            using (var restored = EventWaitHandle.OpenExisting(args[4]))
            using (var ready = EventWaitHandle.OpenExisting(args[4] + ".Ready"))
            using (var app = Process.GetProcessById(appId))
            using (var ended = new EventWaitHandle(false, EventResetMode.ManualReset))
            {
                ended.SafeWaitHandle = new SafeWaitHandle(app.Handle, false);
                ready.Set();
                if (WaitHandle.WaitAny(new WaitHandle[] { restored, ended }) == 1 && IsDesktopIconView(view, owner))
                    ShowWindowAsync(view, 8); // SW_SHOWNA
            }
        }

        public void Dispose()
        {
            if (restored == null)
                return;
            if (IsDesktopIconView(view, owner))
                ShowWindow(view, 8);
            restored.Set();
            restored.Dispose();
            restored = null;
        }

        private static bool IsDesktopIconView(IntPtr window, uint owner)
        {
            uint process;
            if (window == IntPtr.Zero || GetWindowThreadProcessId(window, out process) == 0 || process != owner)
                return false;
            var className = new StringBuilder(64);
            GetClassName(window, className, className.Capacity);
            if (className.ToString() != "SysListView32")
                return false;
            className.Clear();
            GetClassName(GetParent(window), className, className.Capacity);
            return className.ToString() == "SHELLDLL_DefView";
        }

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr window, int command);
        [DllImport("user32.dll")]
        private static extern bool ShowWindowAsync(IntPtr window, int command);
        [DllImport("user32.dll")]
        private static extern IntPtr GetParent(IntPtr window);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr window, StringBuilder name, int length);
        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
    }
}
