using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;

namespace DesktopOrbit
{
    internal sealed class SmoothOrbitSession : IDisposable
    {
        private static readonly string ControlShortcutPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "桌面图标轨道.lnk");

        private readonly List<Bitmap> sprites = new List<Bitmap>();
        private DesktopShell desktop;
        private DesktopLayer layer;
        private DesktopVisibility visibility;
        private DesktopItem[] icons;
        private DesktopPoint[] moving;
        private DesktopPoint[] positions;
        // Sub-pixel render coordinates (float).  The int 'moving'/'positions' above are
        // kept for hit-testing; the layer blits at these float positions so slow orbits
        // glide smoothly instead of stuttering on whole-pixel quantization.
        private float[] renderX;
        private float[] renderY;
        private OrbitPath path;
        private Rectangle area;
        private int horizontalAnchor;
        private int adaptiveInterval = 15;
        private readonly string folder;
        private readonly Action showControls;
        private readonly Action restore;
        private List<string> manualIcons;
        private bool manualMode;
        private Rectangle manualArea;
        private bool hybridMode; // 自动+手动: drive the desktop AND overlay checked manual icons

        internal SmoothOrbitSession(Action showControls, Action restore)
            : this(showControls, restore, null)
        {
        }

        internal SmoothOrbitSession(Action showControls, Action restore, string folder)
        {
            this.showControls = showControls;
            this.restore = restore;
            this.folder = folder;
        }

        internal void SetManualIcons(IEnumerable<string> paths)
        {
            manualMode = paths != null && paths.Any();
            manualIcons = manualMode ? new List<string>(paths) : null;
        }

        // 自动+手动: keep the desktop drive (auto) and ALSO overlay the checked manual
        // icons on the same layer. Additive, no separate restore path needed.
        internal void SetHybrid(IEnumerable<string> paths)
        {
            hybridMode = paths != null && paths.Any();
            manualIcons = hybridMode ? new List<string>(paths) : null;
            manualMode = false; // the desktop (auto) drive is still active
        }

        internal bool CanRestore { get { return desktop != null || OrbitSession.CanRestore; } }
        internal int IconCount { get { return moving.Length; } }
        internal int RingCount { get { return path.RingCount; } }
        internal int AdaptiveInterval { get { return adaptiveInterval; } }
        internal string Folder { get { return folder; } }
        internal string SourceKey { get; set; }

        internal void Start()
        {
            if (manualMode)
            {
                StartManual();
                return;
            }
            if (CanRestore)
                Restore();
            desktop = new DesktopShell(folder);
            if (!desktop.IconsVisible)
                throw new InvalidOperationException("请在桌面右键 → 查看 → 显示桌面图标，然后再试。");

            DesktopItem[] rotating = desktop.Items.Where(item => !IsControl(item)).ToArray();
            if (rotating.Length < 2)
                throw new InvalidOperationException("桌面至少需要两个图标才能形成轨道。");
            icons = rotating.Concat(desktop.Items.Where(IsControl)).ToArray();
            moving = new DesktopPoint[rotating.Length];
            positions = new DesktopPoint[icons.Length];
            renderX = new float[icons.Length];
            renderY = new float[icons.Length];
            area = desktop.LayerWorkArea;
            Rectangle nativeArea = desktop.PrimaryWorkArea;
            for (int i = moving.Length; i < positions.Length; i++)
            {
                DesktopPoint p = icons[i].Position.Point;
                positions[i] = new DesktopPoint(p.X + area.X - nativeArea.X, p.Y + area.Y - nativeArea.Y);
                // Mirror the fixed (non-orbiting) control-icon positions into the float
                // render arrays so they blit at the same spot; FillFloat only writes the
                // orbiting icons (0..moving.Length-1), leaving these untouched.
                renderX[i] = (float)positions[i].X;
                renderY[i] = (float)positions[i].Y;
            }
            int iconSize = desktop.IconSize;
            int spriteWidth = Math.Max(iconSize + 10, desktop.Spacing.X - 3);
            horizontalAnchor = (spriteWidth - iconSize) / 2;
            foreach (DesktopItem item in icons)
                sprites.Add(OrbitIcon.Create(item.Id, spriteWidth, iconSize));

            // 自动+手动: also render the checked manual icons on the same layer (appended
            // after the desktop icons so the path packs them onto the outer ring first).
            int extra = 0;
            if (hybridMode && manualIcons != null && manualIcons.Count > 0)
            {
                extra = manualIcons.Count;
                Array.Resize(ref moving, rotating.Length + extra);
                Array.Resize(ref positions, icons.Length + extra);
                Array.Resize(ref renderX, icons.Length + extra);
                Array.Resize(ref renderY, icons.Length + extra);
                foreach (var p in manualIcons)
                    sprites.Add(IsImageFile(p) ? OrbitIcon.CreateFromImage(p, spriteWidth, iconSize)
                                                : OrbitIcon.CreateFromPath(p, spriteWidth, iconSize));
            }
            layer = new DesktopLayer(desktop.ViewWindow, area, sprites.ToArray(), Open, ShowItemMenu);
        }

        internal void Configure(OrbitShape shape, bool ellipse, int size, int tilt, int offsetX, int offsetY,
            RotationMode mode = RotationMode.Automatic)
        {
            if (manualMode)
            {
                var mpath = new OrbitPath(shape, ellipse, tilt, mode, area, desktop != null ? desktop.Spacing : new DesktopPoint(78, 90),
                    manualIcons.Count, size, offsetX, offsetY);
                layer.SetSpriteScale(mpath.SpriteScale, manualIcons.Count);
                path = mpath;
                adaptiveInterval = ChooseInterval(manualIcons.Count);
                return;
            }
            var next = new OrbitPath(shape, ellipse, tilt, mode, area, desktop.Spacing, moving.Length, size, offsetX, offsetY);
            layer.SetSpriteScale(next.SpriteScale, moving.Length);
            path = next;
            adaptiveInterval = ChooseInterval(moving.Length);
        }

        private void StartManual()
        {
            // Overlay-only: build sprites from the chosen files/images and animate
            // them on a primary-desktop layer. No shell view is moved or hidden.
            desktop = new DesktopShell("");
            area = desktop.PrimaryWorkArea;
            manualArea = area;
            int iconSize = desktop.IconSize;
            int spriteWidth = Math.Max(iconSize + 10, desktop.Spacing.X - 3);
            horizontalAnchor = (spriteWidth - iconSize) / 2;
            moving = new DesktopPoint[manualIcons.Count];
            positions = new DesktopPoint[manualIcons.Count];
            renderX = new float[manualIcons.Count];
            renderY = new float[manualIcons.Count];
            foreach (var p in manualIcons)
                sprites.Add(IsImageFile(p) ? OrbitIcon.CreateFromImage(p, spriteWidth, iconSize)
                                           : OrbitIcon.CreateFromPath(p, spriteWidth, iconSize));
            layer = new DesktopLayer(desktop.ViewWindow, area, sprites.ToArray(), OpenManual, ShowItemMenu);
        }

        private static bool IsImageFile(string path)
        {
            string ext = System.IO.Path.GetExtension(path).ToLowerInvariant();
            return ext == ".ico" || ext == ".png" || ext == ".bmp" || ext == ".jpg" || ext == ".jpeg";
        }

        private void OpenManual(int index)
        {
            string target = manualIcons[index];
            try
            {
                if (IsImageFile(target))
                    return; // images are decorative; nothing to launch
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(target) { UseShellExecute = true });
            }
            catch (Exception error)
            {
                OrbitSession.Log("Open manual item: " + error.Message);
            }
        }

        // More icons -> less frequent full-screen blits so the desktop stays smooth.
        // Rotation speed is delta-time based, so lowering FPS never slows the orbit.
        private static int ChooseInterval(int count)
        {
            // Adaptive frame interval: more icons → fewer full-screen blits so the
            // desktop stays smooth.  The WinForms message-pump timer fires on the
            // UI thread at a steady cadence; 30ms (≈33fps) is smooth for ≤8 icons,
            // scaling up to 110ms for very dense layouts.  Motion is delta-time
            // based, so a lower FPS never slows the orbit.
            // 16ms (=60fps) is the message-pump floor with timeBeginPeriod(1).  We
            // hold a high frame rate up to 30 icons, then step down so dense layouts
            // stay smooth without flooding the full-area UpdateLayeredWindow composite.
            if (count <= 12) return 16;   // 60fps
            if (count <= 30) return 24;   // ~40fps
            if (count <= 60) return 33;   // ~30fps
            return 48;                    // ~20fps for very dense
        }

        internal void Draw(double turns)
        {
            // Sub-pixel: compute float positions once, blit at those exact coords for
            // smooth gliding, and mirror rounded ints into 'positions' for hit-testing.
            path.FillFloat(renderX, renderY, turns);
            for (int i = 0; i < moving.Length; i++)
            {
                moving[i] = new DesktopPoint((int)Math.Round(renderX[i]), (int)Math.Round(renderY[i]));
                positions[i] = moving[i];
            }
            layer.DrawFloat(renderX, renderY, -horizontalAnchor, 0);
            if (manualMode)
                return; // overlay only; keep the real desktop icons visible
            if (visibility == null)
            {
                visibility = new DesktopVisibility(desktop.IconWindow);
                visibility.Hide();
                if (desktop.IconsVisible)
                    throw new InvalidOperationException("Windows 未能切换到动画显示。");
            }
        }

        // Wipe the orbit layer's composited surface so no ghost icons linger when the
        // control window hides (minimize-to-tray) or the program closes.
        internal void ClearLayer()
        {
            if (layer != null)
                layer.ClearBlit();
        }

        internal bool NeedsRestore()
        {
            if (manualMode)
                return false;
            return desktop.IconsVisible || desktop.Count != icons.Length;
        }

        internal int Restore()
        {
            int count = visibility != null && moving != null ? moving.Length : 0;
            if (manualMode)
            {
                Dispose();
                return 0; // nothing was moved/hidden in the shell; just stop
            }
            Dispose();
            if (OrbitSession.CanRestore)
            {
                using (var legacy = new OrbitSession())
                    return legacy.Restore();
            }
            return count;
        }

        private static bool IsControl(DesktopItem item)
        {
            return String.Equals(item.Position.Key, ControlShortcutPath, StringComparison.OrdinalIgnoreCase);
        }

        private void Open(int index)
        {
            // In 自动+手动 the trailing sprites are the manually-picked icons (index >= icons.Length).
            if (hybridMode && manualIcons != null && index >= icons.Length)
            {
                int mi = index - icons.Length;
                if (mi >= 0 && mi < manualIcons.Count)
                {
                    string target = manualIcons[mi];
                    try
                    {
                        if (!IsImageFile(target))
                            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(target) { UseShellExecute = true });
                    }
                    catch (Exception error) { OrbitSession.Log("Open manual hybrid item: " + error.Message); }
                }
                return;
            }
            DesktopItem item = icons[index];
            if (IsControl(item))
            {
                showControls();
                return;
            }
            try { OrbitIcon.Open(item.Id, layer.Handle); }
            catch (Exception error) { OrbitSession.Log("Open desktop item error: " + error.Message); }
        }

        private void ShowItemMenu(int index)
        {
            var menu = new ContextMenuStrip();
            menu.Items.Add("打开", null, (sender, args) => Open(index));
            menu.Items.Add("恢复原位", null, (sender, args) => restore());
            menu.Closed += (sender, args) => menu.Dispose();
            menu.Show(Cursor.Position);
        }

        public void Dispose()
        {
            if (visibility != null)
            {
                visibility.Dispose();
                visibility = null;
            }
            if (layer != null)
            {
                layer.Dispose();
                layer = null;
            }
            foreach (Bitmap sprite in sprites)
                sprite.Dispose();
            sprites.Clear();
            if (desktop != null)
            {
                desktop.Dispose();
                desktop = null;
            }
        }
    }
}
