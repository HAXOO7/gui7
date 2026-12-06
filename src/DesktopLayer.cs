using System;
using System.ComponentModel;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace DesktopOrbit
{
    internal sealed class DesktopLayer : NativeWindow, IDisposable
    {
        private readonly Rectangle area;
        private readonly Bitmap[] sprites;
        private readonly DesktopPoint[] positions;
        private readonly Action<int> open;
        private readonly Action<int> menu;
        private IntPtr dc;
        private IntPtr bitmap;
        private IntPtr previousBitmap;
        private Bitmap frame;
        private Graphics graphics;
        private bool shown;
        private Bitmap[] scaledSprites = new Bitmap[0];
        private int spriteScale = 100;
        private float[] lastBlitX;
        private float[] lastBlitY;
        private bool needsFirstBlit = true;

        internal DesktopLayer(IntPtr parent, Rectangle area, Bitmap[] sprites, Action<int> open, Action<int> menu)
        {
            this.area = area;
            this.sprites = sprites;
            this.open = open;
            this.menu = menu;
            positions = new DesktopPoint[sprites.Length];
            try
            {
                CreateHandle(new CreateParams
                {
                    Caption = "DesktopOrbit Animation",
                    Parent = parent,
                    X = area.X, Y = area.Y, Width = area.Width, Height = area.Height,
                    Style = 0x40000000, // WS_CHILD
                    ExStyle = 0x00080000 | 0x08000000, // WS_EX_LAYERED | WS_EX_NOACTIVATE
                    ClassStyle = 0x0008 // CS_DBLCLKS
                });
                var info = new BitmapInfo
                {
                    HeaderSize = 40, Width = area.Width, Height = -area.Height, Planes = 1, Bits = 32
                };
                IntPtr pixels;
                bitmap = CreateDIBSection(IntPtr.Zero, ref info, 0, out pixels, IntPtr.Zero, 0);
                dc = CreateCompatibleDC(IntPtr.Zero);
                if (bitmap == IntPtr.Zero || dc == IntPtr.Zero)
                    throw new Win32Exception();
                previousBitmap = SelectObject(dc, bitmap);
                if (previousBitmap == IntPtr.Zero)
                    throw new Win32Exception();
                frame = new Bitmap(area.Width, area.Height, area.Width * 4, PixelFormat.Format32bppPArgb, pixels);
                graphics = Graphics.FromImage(frame);
                graphics.CompositingMode = CompositingMode.SourceOver;
                // Native-crisp blit: sprites are pre-rendered at their exact target
                // pixel size (1:1 by default, or a pre-scaled size via SetSpriteScale),
                // so blitting with NearestNeighbor keeps every icon edge as sharp as
                // the real desktop.  A sub-pixel float coordinate just picks the
                // nearest integer pixel (crisp) instead of re-sampling the whole sprite
                // (which HighQualityBicubic did -> the "mushy" look the user saw).
                // Smoothing stays off so we never soft-circle the icon glyphs.
                graphics.InterpolationMode = InterpolationMode.NearestNeighbor;
                graphics.PixelOffsetMode = PixelOffsetMode.None;
                graphics.SmoothingMode = SmoothingMode.None;
                graphics.CompositingQuality = CompositingQuality.Default;
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal void SetSpriteScale(int percent, int movingCount)
        {
            if (percent == spriteScale) return;
            var next = new Bitmap[percent == 100 ? 0 : movingCount];
            try
            {
                for (int i = 0; i < next.Length; i++)
                {
                    Bitmap source = sprites[i];
                    int width = Math.Max(1, source.Width * percent / 100);
                    int height = Math.Max(1, source.Height * percent / 100);
                    var scaled = new Bitmap(width, height, PixelFormat.Format32bppPArgb);
                    next[i] = scaled;
                    using (Graphics resize = Graphics.FromImage(scaled))
                    {
                        // Bicubic (not bilinear) keeps edges sharp when a preset must shrink sprites.
                        resize.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        resize.CompositingQuality = CompositingQuality.HighQuality;
                        resize.PixelOffsetMode = PixelOffsetMode.Half;
                        resize.DrawImage(source, 0, 0, width, height);
                    }
                }
            }
            catch
            {
                DisposeSprites(next);
                throw;
            }
            DisposeSprites(scaledSprites);
            scaledSprites = next;
            spriteScale = percent;
            needsFirstBlit = true; // sprites changed content; must re-blit once
        }

        private static void DisposeSprites(Bitmap[] images)
        {
            foreach (Bitmap image in images)
                if (image != null) image.Dispose();
        }

        // Sub-pixel skip decision: true when every sprite's float render position has
        // moved < 0.5 device-px from the last blit (the anti-aliased appearance is
        // effectively unchanged), so we can skip the expensive UpdateLayeredWindow.
        // The scaledOffX/spriteScale/offsetX/area mirror the per-sprite offset math in
        // DrawFloat so the comparison is against the exact blit coordinates.
        private static bool SameWithin(float[] lastX, float[] lastY, float[] newX, float[] newY,
            int scaledCount, int spriteScale, int offsetX, int offsetY, Rectangle area)
        {
            for (int i = 0; i < newX.Length; i++)
            {
                int off = i < scaledCount ? offsetX * spriteScale / 100 : offsetX;
                float nx = newX[i] + off - area.X;
                float ny = newY[i] + offsetY - area.Y;
                // lastX/lastY were stored as (newX+off, newY+offsetY) before the area
                // offset, so subtract area to get the blit coordinate to compare.
                float px = lastX[i] - area.X;
                float py = lastY[i] - area.Y;
                if (Math.Abs(nx - px) > 0.5f || Math.Abs(ny - py) > 0.5f)
                    return false;
            }
            return true;
        }

        private Bitmap SpriteAt(int index)
        {
            return index < scaledSprites.Length ? scaledSprites[index] : sprites[index];
        }

        // Sub-pixel render: blit each sprite at its exact float coordinate using GDI
        // DrawImage + PointF.  With NearestNeighbor interpolation (set in the ctor) a
        // sub-pixel coordinate picks the nearest integer pixel, keeping every icon as
        // sharp as the native desktop instead of the mushy HighQualityBicubic resample.
        // The integer 'positions' array is kept in sync (rounded) for click hit-testing.
        internal void DrawFloat(float[] pointsX, float[] pointsY, int offsetX, int offsetY)
        {
            graphics.Clear(Color.Transparent);
            for (int i = 0; i < sprites.Length; i++)
            {
                Bitmap image = SpriteAt(i);
                int scaledOffX = i < scaledSprites.Length ? offsetX * spriteScale / 100 : offsetX;
                float x = pointsX[i] + scaledOffX - area.X;
                float y = pointsY[i] + offsetY - area.Y;
                positions[i] = new DesktopPoint((int)Math.Round(x), (int)Math.Round(y));
                // NearestNeighbor blit: native-crisp at 1:1, sub-pixel positioning.
                graphics.DrawImage(image, new PointF(x, y));
            }
            // Skip the costly layered-window composite when nothing moved more than a
            // pixel (in float space) since the last blit.  Comparing the float render
            // positions (not the rounded ints) keeps the sub-pixel anti-aliased glide
            // alive; we only skip when the float delta is below the blit threshold.
            if (lastBlitX != null && !needsFirstBlit && SameWithin(lastBlitX, lastBlitY, pointsX, pointsY, scaledSprites.Length, spriteScale, offsetX, offsetY, area))
                return;
            needsFirstBlit = false;
            if (lastBlitX == null)
            {
                lastBlitX = new float[pointsX.Length];
                lastBlitY = new float[pointsX.Length];
            }
            for (int i = 0; i < pointsX.Length; i++)
            {
                lastBlitX[i] = pointsX[i] + (i < scaledSprites.Length ? offsetX * spriteScale / 100 : offsetX);
                lastBlitY[i] = pointsY[i] + offsetY;
            }

            graphics.Flush(FlushIntention.Sync);

            var origin = new DesktopPoint();
            var size = new DesktopPoint(area.Width, area.Height);
            var blend = new BlendFunction { Alpha = 255, Format = 1 };
            if (!UpdateLayeredWindow(Handle, IntPtr.Zero, IntPtr.Zero, ref size, dc,
                ref origin, 0, ref blend, 2))
                throw new Win32Exception();
            if (!shown)
            {
                const uint ShowWithoutMoving = 0x0001 | 0x0002 | 0x0010 | 0x0040;
                if (!SetWindowPos(Handle, IntPtr.Zero, 0, 0, 0, 0, ShowWithoutMoving))
                    throw new Win32Exception();
                shown = true;
            }
        }

        protected override void WndProc(ref Message message)
        {
            if (message.Msg == 0x0021)
            {
                message.Result = (IntPtr)3; // MA_NOACTIVATE
                return;
            }
            if (message.Msg == 0x0203 || message.Msg == 0x0205)
            {
                int packed = message.LParam.ToInt32();
                int x = (short)packed;
                int y = (short)(packed >> 16);
                for (int i = sprites.Length - 1; i >= 0; i--)
                {
                    Bitmap image = SpriteAt(i);
                    var bounds = new Rectangle(positions[i].X, positions[i].Y, image.Width, image.Height);
                    if (!bounds.Contains(x, y))
                        continue;
                    if (message.Msg == 0x0203)
                        open(i);
                    else
                        menu(i);
                    break;
                }
            }
            base.WndProc(ref message);
        }

        public void Dispose()
        {
            DisposeSprites(scaledSprites);
            scaledSprites = new Bitmap[0];
            if (Handle != IntPtr.Zero)
                DestroyHandle();
            if (graphics != null)
                graphics.Dispose();
            if (frame != null)
                frame.Dispose();
            if (previousBitmap != IntPtr.Zero)
                SelectObject(dc, previousBitmap);
            if (dc != IntPtr.Zero)
                DeleteDC(dc);
            if (bitmap != IntPtr.Zero)
                DeleteObject(bitmap);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BlendFunction
        {
            internal byte Operation, Flags, Alpha, Format;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BitmapInfo
        {
            internal uint HeaderSize;
            internal int Width, Height;
            internal ushort Planes, Bits;
            internal uint Compression, ImageSize;
            internal int XPelsPerMeter, YPelsPerMeter;
            internal uint ColorsUsed, ColorsImportant;
        }

        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern IntPtr CreateDIBSection(IntPtr dc, ref BitmapInfo info, uint usage,
            out IntPtr pixels, IntPtr section, uint offset);
        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")]
        private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
        [DllImport("gdi32.dll")]
        private static extern bool DeleteObject(IntPtr obj);
        [DllImport("gdi32.dll")]
        private static extern bool DeleteDC(IntPtr dc);
        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UpdateLayeredWindow(IntPtr window, IntPtr destination, IntPtr target,
            ref DesktopPoint size, IntPtr source, ref DesktopPoint origin, uint key,
            ref BlendFunction blend, uint flags);
        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y,
            int width, int height, uint flags);
    }
}
