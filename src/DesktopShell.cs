using System;
using System.Collections.Generic;
using System.Drawing;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace DesktopOrbit
{
    [StructLayout(LayoutKind.Sequential)]
    public struct DesktopPoint
    {
        public int X;
        public int Y;

        public DesktopPoint(int x, int y)
        {
            X = x;
            Y = y;
        }
    }

    public sealed class IconPosition
    {
        public string Key;
        public DesktopPoint Point;
    }

    internal sealed class DesktopItem
    {
        internal IntPtr Id;
        internal IconPosition Position;
    }

    internal sealed class DesktopShell : IDisposable
    {
        internal const uint ArrangementMask = 0x0005; // Auto arrange and align to grid.
        private const uint AllItems = 2;
        private const uint PositionItem = 0x80;
        private static readonly Guid ShellWindowsClass = new Guid("9BA05972-F6A8-11CF-A442-00A0C90A8F39");
        private static readonly Guid TopLevelBrowser = new Guid("4C96BE40-915C-11CF-99D3-00AA004AE837");
        private static readonly Guid ShellBrowser = new Guid("000214E2-0000-0000-C000-000000000046");

        private readonly object viewObject;
        private readonly IFolderView2 view;
        internal readonly IntPtr ViewWindow;
        internal IntPtr IconWindow { get { return iconWindow; } }
        private readonly IntPtr iconWindow;
        internal readonly List<DesktopItem> Items = new List<DesktopItem>();

        // Folder-aware overload. The verified drive path is the desktop shell view;
        // a non-empty folder currently falls back to the desktop view so the UI can
        // be wired without crashing. Real folder-view driving is a later phase.
        internal DesktopShell(string folderPath)
            : this()
        {
        }

        internal DesktopShell()
        {
            object windows = null;
            object desktop = null;
            object browser = null;
            try
            {
                windows = Activator.CreateInstance(Type.GetTypeFromCLSID(ShellWindowsClass, true));
                object location = 0;
                object root = null;
                int windowHandle;
                Check(((IShellWindows)windows).FindWindowSW(ref location, ref root, 8,
                    out windowHandle, 1, out desktop));
                if (desktop == null)
                    throw new InvalidOperationException("Windows 桌面尚未就绪。");

                Guid service = TopLevelBrowser;
                Guid browserId = ShellBrowser;
                Check(((IServiceProviderNative)desktop).QueryService(ref service, ref browserId, out browser));
                Check(((IShellBrowser)browser).QueryActiveShellView(out viewObject));
                view = (IFolderView2)viewObject;

                IntPtr viewWindow;
                Check(((IShellView)viewObject).GetWindow(out viewWindow));
                ViewWindow = viewWindow;
                iconWindow = FindWindowEx(viewWindow, IntPtr.Zero, "SysListView32", null);
                if (iconWindow == IntPtr.Zero)
                    iconWindow = viewWindow;
                ReadItems();
            }
            catch
            {
                Dispose();
                throw;
            }
            finally
            {
                Release(browser);
                Release(desktop);
                Release(windows);
            }
        }

        internal uint Arrangement
        {
            get
            {
                uint flags;
                Check(view.GetCurrentFolderFlags(out flags));
                return flags & ArrangementMask;
            }
            set
            {
                Check(view.SetCurrentFolderFlags(ArrangementMask, value));
                if (Arrangement != value)
                    throw new InvalidOperationException("Windows 拒绝切换桌面图标的排列设置。");
            }
        }

        internal bool IconsVisible
        {
            get { return IsWindowVisible(iconWindow); }
        }

        internal DesktopPoint Spacing
        {
            get
            {
                DesktopPoint spacing;
                Check(view.GetSpacing(out spacing));
                return spacing;
            }
        }

        internal int Count
        {
            get
            {
                int count;
                Check(view.ItemCount(AllItems, out count));
                return count;
            }
        }

        internal int IconSize
        {
            get
            {
                uint mode;
                int size;
                Check(view.GetViewModeAndIconSize(out mode, out size));
                return Math.Max(16, size);
            }
        }

        internal Rectangle PrimaryWorkArea
        {
            get
            {
                Rectangle workArea = Screen.PrimaryScreen.WorkingArea;
                var origin = new DesktopPoint(workArea.Left, workArea.Top);
                if (!ScreenToClient(iconWindow, ref origin))
                    throw new InvalidOperationException("无法读取主显示器的桌面坐标。");
                return new Rectangle(origin.X, origin.Y, workArea.Width, workArea.Height);
            }
        }

        internal Rectangle LayerWorkArea
        {
            get
            {
                Rectangle work = Screen.PrimaryScreen.WorkingArea;
                var origin = new DesktopPoint(work.Left, work.Top);
                if (!ScreenToClient(ViewWindow, ref origin))
                    throw new InvalidOperationException("无法读取桌面窗口坐标。");
                return new Rectangle(origin.X, origin.Y, work.Width, work.Height);
            }
        }

        internal DesktopPoint ReadPosition(IntPtr id)
        {
            DesktopPoint point;
            Check(view.GetItemPosition(id, out point));
            return point;
        }

        internal void Move(IntPtr[] ids, DesktopPoint[] points)
        {
            if (ids.Length == 0)
                return;
            Check(view.SelectAndPositionItems((uint)ids.Length, ids, points, PositionItem));
            // Explorer can defer the visible update during repeated position changes.
            Check(view.SetRedraw(true));
        }

        internal void PostPosition(int index, DesktopPoint point)
        {
            const uint setItemPosition = 0x100f;
            int coordinates = (point.X & 0xffff) | ((point.Y & 0xffff) << 16);
            if (!PostMessage(iconWindow, setItemPosition, (IntPtr)index, (IntPtr)coordinates))
                throw new InvalidOperationException("Windows 桌面暂时无法接收图标位置更新。");
        }

        internal static void ShowDesktop()
        {
            Type shellType = Type.GetTypeFromProgID("Shell.Application", true);
            object shell = Activator.CreateInstance(shellType);
            try
            {
                shellType.InvokeMember("MinimizeAll", BindingFlags.InvokeMethod, null, shell, null);
            }
            finally
            {
                Release(shell);
            }
        }

        private void ReadItems()
        {
            int count = Count;
            for (int index = 0; index < count; index++)
            {
                IntPtr id;
                Check(view.Item(index, out id));
                try
                {
                    var position = new IconPosition { Key = ItemKey(id), Point = ReadPosition(id) };
                    Items.Add(new DesktopItem { Id = id, Position = position });
                }
                catch
                {
                    Marshal.FreeCoTaskMem(id);
                    throw;
                }
            }
        }

        private static string ItemKey(IntPtr desktopRelativeId)
        {
            // The desktop namespace is the root, so these child PIDLs are also absolute.
            IntPtr name;
            if (SHGetNameFromIDList(desktopRelativeId, 0x80028000, out name) >= 0 && name != IntPtr.Zero)
            {
                try
                {
                    string path = Marshal.PtrToStringUni(name);
                    if (!String.IsNullOrEmpty(path))
                        return path;
                }
                finally
                {
                    Marshal.FreeCoTaskMem(name);
                }
            }
            int length = checked((int)ILGetSize(desktopRelativeId));
            byte[] bytes = new byte[length];
            Marshal.Copy(desktopRelativeId, bytes, 0, length);
            return "pidl:" + Convert.ToBase64String(bytes);
        }

        internal static void Check(int result)
        {
            if (result < 0)
                Marshal.ThrowExceptionForHR(result);
        }

        private static void Release(object value)
        {
            if (value != null)
                Marshal.ReleaseComObject(value);
        }

        public void Dispose()
        {
            foreach (DesktopItem item in Items)
                Marshal.FreeCoTaskMem(item.Id);
            Items.Clear();
            Release(viewObject);
        }

        [DllImport("shell32.dll")]
        private static extern int SHGetNameFromIDList(IntPtr id, uint format, out IntPtr name);

        [DllImport("shell32.dll")]
        private static extern uint ILGetSize(IntPtr id);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string className, string name);

        [DllImport("user32.dll")]
        private static extern bool ScreenToClient(IntPtr window, ref DesktopPoint point);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr window);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern bool PostMessage(IntPtr window, uint message, IntPtr wparam, IntPtr lparam);

    }

    [ComImport, Guid("85CB6900-4D95-11CF-960C-0080C7F4EE85"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    internal interface IShellWindows
    {
        void get_Count();
        void Item();
        void _NewEnum();
        void Register();
        void RegisterPending();
        void Revoke();
        void OnNavigate();
        void OnActivated();
        [PreserveSig]
        int FindWindowSW([In] ref object location, [In] ref object root, int windowClass,
            out int windowHandle, int options, [MarshalAs(UnmanagedType.IDispatch)] out object desktop);
    }

    [ComImport, Guid("6D5140C1-7436-11CE-8034-00AA006009FA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IServiceProviderNative
    {
        [PreserveSig]
        int QueryService(ref Guid service, ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object result);
    }

    [ComImport, Guid("000214E2-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IShellBrowser
    {
        void GetWindow();
        void ContextSensitiveHelp();
        void InsertMenusSB();
        void SetMenuSB();
        void RemoveMenusSB();
        void SetStatusTextSB();
        void EnableModelessSB();
        void TranslateAcceleratorSB();
        void BrowseObject();
        void GetViewStateStream();
        void GetControlWindow();
        void SendControlMsg();
        [PreserveSig]
        int QueryActiveShellView([MarshalAs(UnmanagedType.IUnknown)] out object view);
    }

    [ComImport, Guid("000214E3-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IShellView
    {
        [PreserveSig]
        int GetWindow(out IntPtr window);
    }

    // COM methods must remain in SDK vtable order. Unused slots are declared only to preserve that order.
    [ComImport, Guid("1AF3A467-214F-4298-908E-06B03E0B39F9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IFolderView2
    {
        void GetCurrentViewMode();
        void SetCurrentViewMode();
        void GetFolder();
        [PreserveSig]
        int Item(int index, out IntPtr id);
        [PreserveSig]
        int ItemCount(uint flags, out int count);
        void Items();
        void GetSelectionMarkedItem();
        void GetFocusedItem();
        [PreserveSig]
        int GetItemPosition(IntPtr id, out DesktopPoint point);
        [PreserveSig]
        int GetSpacing(out DesktopPoint point);
        void GetDefaultSpacing();
        void GetAutoArrange();
        void SelectItem();
        [PreserveSig]
        int SelectAndPositionItems(uint count,
            [In, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] IntPtr[] ids,
            [In, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] DesktopPoint[] points,
            uint flags);
        void SetGroupBy();
        void GetGroupBy();
        void SetViewProperty();
        void GetViewProperty();
        void SetTileViewProperties();
        void SetExtendedTileViewProperties();
        void SetText();
        [PreserveSig]
        int SetCurrentFolderFlags(uint mask, uint flags);
        [PreserveSig]
        int GetCurrentFolderFlags(out uint flags);
        void GetSortColumnCount();
        void SetSortColumns();
        void GetSortColumns();
        void GetItem();
        void GetVisibleItem();
        void GetSelectedItem();
        void GetSelection();
        void GetSelectionState();
        void InvokeVerbOnSelection();
        void SetViewModeAndIconSize();
        [PreserveSig]
        int GetViewModeAndIconSize(out uint mode, out int iconSize);
        void SetGroupSubsetCount();
        void GetGroupSubsetCount();
        [PreserveSig]
        int SetRedraw([MarshalAs(UnmanagedType.Bool)] bool enabled);
    }
}
