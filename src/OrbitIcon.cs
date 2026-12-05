using System;
using System.ComponentModel;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;

namespace DesktopOrbit
{
    internal static class OrbitIcon
    {
        // Build a sprite from an arbitrary file path (its icon + leaf name).
        internal static Bitmap CreateFromPath(string path, int width, int iconSize)
        {
            string name = System.IO.Path.GetFileNameWithoutExtension(path);
            Bitmap bmpIcon = LoadIconFromFile(path);
            return BuildSprite(bmpIcon, iconSize, width, name, bmpIcon);
        }

        // Build a sprite from an image file you picked (the "贴一张图" case).
        internal static Bitmap CreateFromImage(string imagePath, int width, int iconSize)
        {
            string name = System.IO.Path.GetFileNameWithoutExtension(imagePath);
            Bitmap image;
            try
            {
                image = (Bitmap)Image.FromFile(imagePath);
            }
            catch
            {
                return CreatePlaceholder(width, iconSize, name);
            }
            try
            {
                var scaled = new Bitmap(width, iconSize, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
                using (Graphics g = Graphics.FromImage(scaled))
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.DrawImage(image, 0, 0, width, iconSize);
                }
                return BuildSprite(scaled, iconSize, width, name, scaled);
            }
            finally
            {
                image.Dispose();
            }
        }

        private static Bitmap LoadIconFromFile(string path)
        {
            try
            {
                using (Icon icon = Icon.ExtractAssociatedIcon(path))
                {
                    if (icon != null)
                        return icon.ToBitmap();
                }
            }
            catch { }
            return new Bitmap(16, 16);
        }

        private static Bitmap CreatePlaceholder(int width, int iconSize, string name)
        {
            var bmp = new Bitmap(width, iconSize, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.FromArgb(0, 0, 0, 0));
                using (var b = new SolidBrush(Color.FromArgb(80, 80, 80)))
                    g.FillRectangle(b, width / 4, 0, iconSize - width / 2, iconSize);
            }
            return bmp;
        }

        // Shared sprite layout: transparent hit-area + centered icon + label.
        private static Bitmap BuildSprite(Bitmap iconBmp, int iconSize, int width, string label, Bitmap ownedIcon)
        {
            int fontSize = Math.Max(11, Math.Min(18, width / 8));
            var sprite = new Bitmap(width, iconSize + fontSize * 3, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
            try
            {
                using (Graphics graphics = Graphics.FromImage(sprite))
                using (var font = new Font("Microsoft YaHei UI", fontSize, GraphicsUnit.Pixel))
                using (var format = new StringFormat
                {
                    Alignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter,
                    FormatFlags = StringFormatFlags.LineLimit
                })
                using (var hitArea = new SolidBrush(Color.FromArgb(1, 0, 0, 0)))
                {
                    graphics.CompositingMode = CompositingMode.SourceCopy;
                    graphics.FillRectangle(hitArea, (width - iconSize) / 2, 0, iconSize, iconSize);
                    graphics.CompositingMode = CompositingMode.SourceOver;
                    if (iconBmp != null)
                    {
                        using (Bitmap scaledIcon = new Bitmap(width, iconSize, System.Drawing.Imaging.PixelFormat.Format32bppPArgb))
                        using (Graphics ig = Graphics.FromImage(scaledIcon))
                        {
                            DrawCrisp(iconBmp, ig, 0, 0, width, iconSize);
                            graphics.DrawImage(scaledIcon, (width - iconSize) / 2, 0, iconSize, iconSize);
                        }
                    }
                    if (!String.IsNullOrEmpty(label))
                    {
                        graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                        var rect = new RectangleF(0, iconSize + 3, width, fontSize * 2.8f);
                        rect.Offset(1, 1);
                        graphics.DrawString(label, font, Brushes.Black, rect, format);
                        rect.Offset(-1, -1);
                        graphics.DrawString(label, font, Brushes.White, rect, format);
                    }
                }
            }
            finally
            {
                if (ownedIcon != null && !ReferenceEquals(ownedIcon, iconBmp))
                    ownedIcon.Dispose();
            }
            return sprite;
        }

        // Draw a (now native-resolution) shell icon into the sprite without smearing.
        // BIGICON gives 48px; at ~48px target this is essentially 1:1, so quality is preserved.
        private static void DrawCrisp(Bitmap source, Graphics g, int x, int y, int w, int h)
        {
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            g.SmoothingMode = SmoothingMode.HighQuality;
            g.CompositingQuality = CompositingQuality.HighQuality;
            g.DrawImage(source, x, y, w, h);
        }

        internal static Bitmap Create(IntPtr id, int width, int iconSize)
        {
            FileInfo info;
            // 0x100 SHGFI_ICON | 0x400 SHGFI_BIGICON (48px) | 0x008 | 0x020 overlays.
            // BIGICON gives a native-resolution icon instead of a 32px small icon that
            // we would have to blur-up, which was the main source of the mushy look.
            const uint IconAndName = 0x100 | 0x400 | 0x008 | 0x020;
            SHGetFileInfo(id, 0, out info, (uint)Marshal.SizeOf(typeof(FileInfo)), IconAndName);
            int fontSize = Math.Max(11, Math.Min(18, width / 8));
            var sprite = new Bitmap(width, iconSize + fontSize * 3, PixelFormat.Format32bppPArgb);
            try
            {
                using (Graphics graphics = Graphics.FromImage(sprite))
                using (var font = new Font("Microsoft YaHei UI", fontSize, GraphicsUnit.Pixel))
                using (var format = new StringFormat
                {
                    Alignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter,
                    FormatFlags = StringFormatFlags.LineLimit
                })
                using (var hitArea = new SolidBrush(Color.FromArgb(1, 0, 0, 0)))
                {
                    graphics.CompositingMode = CompositingMode.SourceCopy;
                    graphics.FillRectangle(hitArea, (width - iconSize) / 2, 0, iconSize, iconSize);
                    graphics.CompositingMode = CompositingMode.SourceOver;
                    Icon icon = info.Icon == IntPtr.Zero ? SystemIcons.Application : Icon.FromHandle(info.Icon);
                    using (Bitmap pixels = icon.ToBitmap())
                    {
                        DrawCrisp(pixels, graphics, (width - iconSize) / 2, 0, iconSize, iconSize);
                    }

                    if (!String.IsNullOrEmpty(info.DisplayName))
                    {
                        graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                        var label = new RectangleF(0, iconSize + 3, width, fontSize * 2.8f);
                        label.Offset(1, 1);
                        graphics.DrawString(info.DisplayName, font, Brushes.Black, label, format);
                        label.Offset(-1, -1);
                        graphics.DrawString(info.DisplayName, font, Brushes.White, label, format);
                    }
                }
                return sprite;
            }
            catch
            {
                sprite.Dispose();
                throw;
            }
            finally
            {
                if (info.Icon != IntPtr.Zero)
                    DestroyIcon(info.Icon);
            }
        }

        internal static void Open(IntPtr id, IntPtr owner)
        {
            var execution = new ExecuteInfo
            {
                Size = Marshal.SizeOf(typeof(ExecuteInfo)),
                Mask = 0x00000004 | 0x00004000,
                Owner = owner, Show = 1, Id = id
            };
            if (!ShellExecuteEx(ref execution))
                throw new Win32Exception();
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct FileInfo
        {
            internal IntPtr Icon;
            internal int Index;
            internal uint Attributes;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            internal string DisplayName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
            internal string TypeName;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ExecuteInfo
        {
            internal int Size, Mask;
            internal IntPtr Owner, Verb, File, Parameters, Directory;
            internal int Show;
            internal IntPtr Instance, Id, Class, ClassKey;
            internal uint HotKey;
            internal IntPtr IconOrMonitor, Process;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr SHGetFileInfo(IntPtr id, uint attributes, out FileInfo info,
            uint size, uint flags);
        [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool ShellExecuteEx(ref ExecuteInfo info);
        [DllImport("user32.dll")]
        private static extern bool DestroyIcon(IntPtr icon);
    }
}
