using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Xml.Serialization;

namespace DesktopOrbit
{
    public sealed class LayoutBackup
    {
        public uint Arrangement;
        public List<IconPosition> Icons;
    }

    internal sealed class OrbitSession : IDisposable
    {
        internal static readonly string StateDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DesktopOrbit");
        private static readonly string ControlShortcutPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "桌面图标轨道.lnk");
        private static readonly string BackupPath = Path.Combine(StateDirectory, "OriginalLayout.xml");
        private static readonly XmlSerializer Serializer = new XmlSerializer(typeof(LayoutBackup));

        private DesktopShell desktop;
        private IntPtr[] ids;
        private int[] visualIndices;
        private DesktopPoint[] points;
        private DesktopPoint[] lastVisualPoints;
        private OrbitPath path;

        internal static bool CanRestore { get { return File.Exists(BackupPath); } }
        internal int IconCount { get { return ids.Length; } }
        internal int RingCount { get { return path.RingCount; } }

        internal void Start()
        {
            if (CanRestore)
                Restore();

            desktop = new DesktopShell();
            if (!desktop.IconsVisible)
                throw new InvalidOperationException("请在桌面右键 → 查看 → 显示桌面图标，然后再试。");
            var movingItems = desktop.Items.Where(item => !String.Equals(item.Position.Key,
                ControlShortcutPath, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (movingItems.Length < 2)
                throw new InvalidOperationException("桌面至少需要两个图标才能形成轨道。");

            var original = new LayoutBackup
            {
                Arrangement = desktop.Arrangement,
                Icons = movingItems.Select(item => item.Position).ToList()
            };
            if (original.Icons.Select(icon => icon.Key).Distinct(StringComparer.OrdinalIgnoreCase).Count() != movingItems.Length)
                throw new InvalidOperationException("有桌面图标无法唯一识别，无法可靠备份。");

            Directory.CreateDirectory(StateDirectory);
            string tempPath = Path.Combine(StateDirectory, "Layout-" + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                using (var file = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    Serializer.Serialize(file, original);
                    file.Flush(true);
                }
                File.Move(tempPath, BackupPath);
            }
            finally
            {
                if (File.Exists(tempPath))
                    File.Delete(tempPath);
            }

            if (original.Arrangement != 0)
                desktop.Arrangement = 0;
            ids = movingItems.Select(item => item.Id).ToArray();
            visualIndices = movingItems.Select(item => desktop.Items.IndexOf(item)).ToArray();
            points = new DesktopPoint[ids.Length];
            lastVisualPoints = movingItems.Select(item => item.Position.Point).ToArray();
        }

        internal void Configure(bool ellipse, int size, int tilt, int offsetX, int offsetY)
        {
            path = new OrbitPath(desktop.PrimaryWorkArea, desktop.Spacing, ids.Length, ellipse,
                size, tilt, offsetX, offsetY);
        }

        internal void Draw(double turns)
        {
            path.Fill(points, turns);
            desktop.Move(ids, points);
        }

        internal void DrawNative(double turns)
        {
            path.Fill(points, turns);
            for (int i = 0; i < ids.Length; i++)
            {
                if (!Near(points[i], lastVisualPoints[i], 0))
                    desktop.PostPosition(visualIndices[i], points[i]);
                lastVisualPoints[i] = points[i];
            }
        }

        internal void VerifyMove()
        {
            int checkedCount = Math.Min(5, ids.Length);
            for (int i = 0; i < checkedCount; i++)
            {
                if (!Near(desktop.ReadPosition(ids[i]), points[i], 2))
                    throw new InvalidOperationException("Windows 未按轨道坐标移动图标。");
            }
        }

        internal bool NeedsRestore()
        {
            return !desktop.IconsVisible || desktop.Count != desktop.Items.Count || desktop.Arrangement != 0;
        }

        internal int Restore()
        {
            Dispose();
            if (!CanRestore)
                return 0;

            LayoutBackup saved;
            using (var file = File.OpenRead(BackupPath))
                saved = (LayoutBackup)Serializer.Deserialize(file);
            var original = saved.Icons.ToDictionary(icon => icon.Key, StringComparer.OrdinalIgnoreCase);
            using (var current = new DesktopShell())
            {
                var known = current.Items.Where(item => original.ContainsKey(item.Position.Key)).ToList();
                if (known.Count == 0 && saved.Icons.Count != 0)
                    throw new InvalidOperationException("目前读不到备份中的桌面图标。");

                IntPtr[] knownIds = known.Select(item => item.Id).ToArray();
                DesktopPoint[] target = known.Select(item => original[item.Position.Key].Point).ToArray();
                bool positionsMatch = known.Select((item, index) => Near(item.Position.Point, target[index], 0)).All(match => match);
                if (!positionsMatch)
                {
                    if (current.Arrangement != 0)
                        current.Arrangement = 0;
                    current.Move(knownIds, target);
                    WaitForPositions(current, knownIds, target);
                }

                if (current.Arrangement != saved.Arrangement)
                    current.Arrangement = saved.Arrangement;
                WaitForPositions(current, knownIds, target);
                File.Delete(BackupPath);
                return known.Count;
            }
        }

        private static void WaitForPositions(DesktopShell shell, IntPtr[] items, DesktopPoint[] target)
        {
            for (int attempt = 0; attempt < 5; attempt++)
            {
                bool match = true;
                for (int i = 0; i < items.Length; i++)
                {
                    if (Near(shell.ReadPosition(items[i]), target[i], 0))
                        continue;
                    match = false;
                    break;
                }
                if (match)
                    return;
                Thread.Sleep(45);
            }
            throw new InvalidOperationException("部分图标尚未回到原位，原始布局备份已保留。");
        }

        private static bool Near(DesktopPoint a, DesktopPoint b, int tolerance)
        {
            return Math.Abs(a.X - b.X) <= tolerance && Math.Abs(a.Y - b.Y) <= tolerance;
        }

        internal static void Log(string message)
        {
            try
            {
                Directory.CreateDirectory(StateDirectory);
                File.AppendAllText(Path.Combine(StateDirectory, "Status.log"),
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + message + Environment.NewLine);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        public void Dispose()
        {
            if (desktop == null)
                return;
            desktop.Dispose();
            desktop = null;
        }
    }

    internal enum RotationMode
    {
        Automatic,
        SingleRing,
        CounterRotating
    }

    // Overall path shape the whole set of icons travels along (they all
    // move together around one closed curve; there is no per-icon pose).
    internal enum OrbitShape
    {
        Circle = 0,
        Ellipse = 1,
        ObliqueLeft = 2,   // tilted ring (counter-clockwise)
        ObliqueRight = 3,  // tilted ring (clockwise)
        Line = 4,          // ping-pong sweep across a horizontal band
        XCross = 5,        // bowtie / X trace
        Triangle = 6,      // triangle loop
        Custom = 7         // user-drawn control points
    }

    internal static class OrbitShapes
    {
        internal static readonly string[] Names =
        {
            "平圆", "椭圆", "左斜圆", "右斜圆", "中心直线", "X 循环", "三角循环", "自定义"
        };
        internal static OrbitShape Parse(string name)
        {
            for (int i = 0; i < Names.Length; i++)
                if (String.Equals(Names[i], name, StringComparison.Ordinal))
                    return (OrbitShape)i;
            return OrbitShape.Circle;
        }
    }

    internal sealed class OrbitPath
    {
        private double centerX;
        private double centerY;
        private double cosine;
        private double sine;
        private RotationMode mode;
        private readonly List<Ring> rings = new List<Ring>();
        private OrbitShape shape;
        private double shapeSquash;   // vertical scale for ellipses/obliques
        private double lineHalfWidth;  // 中心直线: half-extent of the straight sweep
        private double lineIconPitch;  // 中心直线: even spacing between icons on the line

        internal int RingCount { get { return rings.Count; } }
        internal int SpriteScale { get; private set; }

        internal OrbitPath(Rectangle work, DesktopPoint spacing, int count, bool ellipse,
            int size, int tilt, int offsetX, int offsetY, RotationMode mode = RotationMode.Automatic)
        {
            // legacy overload: default to a circle/ellipse path
            var s = ellipse ? OrbitShape.Ellipse : OrbitShape.Circle;
            Init(s, ellipse, tilt, mode, work, spacing, count, size, offsetX, offsetY);
        }

        internal OrbitPath(OrbitShape shape, bool ellipse, int tilt, RotationMode mode,
            Rectangle work, DesktopPoint spacing, int count,
            int size, int offsetX, int offsetY)
        {
            Init(shape, ellipse, tilt, mode, work, spacing, count, size, offsetX, offsetY);
        }

        private void Init(OrbitShape shape, bool ellipse, int tilt, RotationMode mode,
            Rectangle work, DesktopPoint spacing, int count,
            int size, int offsetX, int offsetY)
        {
            this.shape = shape;
            this.mode = mode;
            SpriteScale = 100;
            double angle = ellipse ? tilt * Math.PI / 180 : 0;
            cosine = Math.Cos(angle);
            sine = Math.Sin(angle);

            // Sample the shape's true local bounding box (including ring tilt and
            // per-shape squash) so the radius is sized to keep every shape on-screen.
            this.shapeSquash = (shape == OrbitShape.Ellipse) ? 0.63 :
                               (shape == OrbitShape.XCross) ? 0.7 :
                               (shape == OrbitShape.Line) ? 0.18 :
                               (shape == OrbitShape.ObliqueLeft || shape == OrbitShape.ObliqueRight) ? 0.7 : 1;
            double ringTilt = shape == OrbitShape.ObliqueLeft ? -0.5 :
                              shape == OrbitShape.ObliqueRight ? 0.5 : 0;
            double localExtentX, localExtentY;
            double halfMaxX = 0, halfMaxY = 0;
            for (int i = 0; i < 360; i++)
            {
                double a = 2 * Math.PI * i / 360;
                double nx, ny;
                ShapePoint(shape, 1.0, this.shapeSquash, a, ringTilt, out nx, out ny);
                halfMaxX = Math.Max(halfMaxX, Math.Abs(nx));
                halfMaxY = Math.Max(halfMaxY, Math.Abs(ny));
            }
            // account for the outer rotation by (angle)
            double c1 = cosine, s1 = sine;
            // rotated AABB: extent on each axis is |cos|*w + |sin|*h
            localExtentX = Math.Abs(c1) * halfMaxX + Math.Abs(s1) * halfMaxY;
            localExtentY = Math.Abs(s1) * halfMaxX + Math.Abs(c1) * halfMaxY;
            double aspect = ellipse ? 0.63 : 1;
            double extentX = Math.Max(localExtentX, 0.5);
            double extentY = Math.Max(localExtentY, 0.5);
            double availableX = Math.Max(30, (work.Width - spacing.X) / 2.0 - 10);
            double availableY = Math.Max(30, (work.Height - spacing.Y) / 2.0 - 10);
            double radius = Math.Min(availableX / extentX, availableY / extentY) * size / 100.0;
            centerX = work.Left + (work.Width - spacing.X) / 2.0
                + (availableX - extentX * radius) * offsetX / 100.0 + spacing.X * 0.25;
            centerY = work.Top + (work.Height - spacing.Y) / 2.0
                + (availableY - extentY * radius) * offsetY / 100.0 + spacing.Y * 0.25;

            // per-shape geometry
            double rx = radius;
            double ry = radius * this.shapeSquash;
            double gap = Math.Max(30, Math.Max(spacing.X, spacing.Y * 0.83));
            // 中心直线: icons sit evenly along a straight line of half-width `rx` and the
            // whole row ping-pongs. Pitch keeps neighbouring icons from overlapping.
            lineHalfWidth = rx;
            lineIconPitch = count > 1 ? (2 * rx / (count - 1)) : rx;
            double ringStep = gap / (this.shapeSquash == 0 ? 1 : this.shapeSquash);
            if (mode != RotationMode.Automatic)
            {
                AddFixedRings(rx, ry, ringStep, gap, count);
                return;
            }

            var capacity = new List<Ring>();
            int totalCapacity = 0;
            for (double outer = rx; outer >= Math.Min(rx, gap / 2); outer -= ringStep)
            {
                var ring = new Ring(outer, outer * this.shapeSquash, shape);
                totalCapacity += Math.Max(1, (int)(ring.Length / gap));
                capacity.Add(ring);
                if (totalCapacity >= count)
                    break;
            }

            // Anti-pile-up model: a ring of arc length L holds at most floor(L / gap)
            // icons at the desired separation. Walk rings outer-to-inner filling each to
            // its comfortable capacity. If the icons run out of room, we deliberately keep
            // them on the LARGEST ring at a looser spacing instead of cramming the
            // overflow into the tiny innermost ring (which is what caused the pile-ups).
            int remaining = count;
            Ring overflowRing = null;
            foreach (Ring ring in capacity)
            {
                int room = Math.Max(1, (int)(ring.Length / gap));
                int give = Math.Max(0, Math.Min(remaining, room));
                ring.Count = give;
                if (give > 0)
                {
                    rings.Add(ring);
                    remaining -= give;
                }
                overflowRing = ring;
                if (remaining == 0)
                    break;
            }
            // Icons that still don't fit anywhere get spread onto the biggest ring at a
            // looser-than-ideal gap (preferred to overlapping icons).
            if (remaining > 0 && overflowRing != null)
                overflowRing.Count += remaining;
            if (rings.Count == 0)
            {
                var single = new Ring(rx, ry, shape);
                single.Count = count;
                rings.Add(single);
            }
        }

        private void AddFixedRings(double rx, double ry, double ringStep, double gap, int count)
        {
            var outer = new Ring(rx, ry, shape) { Count = count };
            rings.Add(outer);
            double spacing = outer.Length / count;
            if (mode == RotationMode.CounterRotating && count > 1)
            {
                double innerRx = Math.Max(rx * 0.55, Math.Min(rx * 0.72, rx - ringStep));
                var inner = new Ring(innerRx, innerRx * (ry / rx), shape);
                outer.Count = Math.Max(1, Math.Min(count - 1,
                    (int)Math.Round(count * outer.Length / (outer.Length + inner.Length))));
                inner.Count = count - outer.Count;
                rings.Add(inner);
                spacing = Math.Min(outer.Length / outer.Count, inner.Length / inner.Count);
                spacing = Math.Min(spacing, (rx - innerRx) * (ry / rx));
            }
            // Keep icons large for clarity: floor at 70% (not 35%) and round gently so
            // sprites are rarely shrunk (shrinking re-blurs the native 48px icons).
            int scale = (int)(Math.Floor(20 * spacing / gap / 5.0) * 5);
            SpriteScale = Math.Min(100, Math.Max(70, scale));
        }

        // Closed-curve point generator for the chosen shape.  Returns an
        // offset (x, y) in ring-local coordinates for a given arc fraction.
        private static void ShapePoint(OrbitShape shape, double rx, double ry,
            double angle, double tilt, out double x, out double y)
        {
            switch (shape)
            {
                case OrbitShape.Line:
                    // 中心直线循环: icons travel along a single straight horizontal line,
                    // ping-ponging (left->right then back) so it reads as a flat sweep,
                    // not a closed loop that folds back on itself and piles up.
                    // A full "loop" = one right sweep + one left sweep.
                    {
                        double lp = angle / (2 * Math.PI); // 0..1
                        // triangle wave: 0->1 over the first half, 1->0 over the second
                        double tri = lp < 0.5 ? 2 * lp : 2 - 2 * lp;
                        x = rx * (2 * tri - 1);
                        y = 0; // perfectly flat line
                    }
                    break;
                case OrbitShape.XCross:
                    // Astroid (4-cusp rounded star): reads like an X but the cusps are
                    // rounded, so evenly-arc-spaced icons never converge on a point.
                    {
                        double c = Math.Cos(angle), s = Math.Sin(angle);
                        x = rx * c * c * c * 2.0; // cos^3 astroid, doubled to fill width
                        y = ry * s * s * s * 2.0; // sin^3 astroid, doubled to fill height
                    }
                    break;
                case OrbitShape.Triangle:
                    // equilateral triangle inscribed in (rx, ry), linear along edges
                    {
                        double f = angle / (2 * Math.PI);
                        double s = f * 3.0;
                        int vi = (int)s % 3;
                        double ff = s - (int)s;
                        double a0 = Math.PI * 2 * vi / 3 + Math.PI / 2;
                        double a1 = Math.PI * 2 * (vi + 1) / 3 + Math.PI / 2;
                        double x0 = rx * Math.Cos(a0), y0 = ry * Math.Sin(a0);
                        double x1 = rx * Math.Cos(a1), y1 = ry * Math.Sin(a1);
                        x = (1 - ff) * x0 + ff * x1;
                        y = (1 - ff) * y0 + ff * y1;
                    }
                    break;
                default: // Circle, Ellipse, ObliqueLeft/Right, Custom
                    x = rx * Math.Cos(angle);
                    y = ry * Math.Sin(angle);
                    break;
            }
            if (tilt != 0)
            {
                double c = Math.Cos(tilt), s = Math.Sin(tilt);
                double tx = x * c - y * s;
                double ty = x * s + y * c;
                x = tx; y = ty;
            }
        }

        internal void Fill(DesktopPoint[] points, double turns)
        {
            float[] fx = new float[points.Length];
            float[] fy = new float[points.Length];
            FillFloat(fx, fy, turns);
            for (int i = 0; i < points.Length; i++)
                points[i] = new DesktopPoint((int)Math.Round(fx[i]), (int)Math.Round(fy[i]));
        }

        // Sub-pixel (float) variant used for smooth rendering.  The int Fill() above
        // quantizes to whole pixels, which makes slow orbits visibly stutter (icons
        // hold still for a few frames, then jump 1px).  Renderers that can take a
        // float coordinate use this to glide between pixels with anti-aliasing.
        internal void FillFloat(float[] fx, float[] fy, double turns)
        {
            // 中心直线: the whole row of icons translates left<->right (ping-pong) along
            // one straight line. Even spacing is guaranteed by construction (pitch), so
            // icons never pile up the way a folded closed loop would.
            if (shape == OrbitShape.Line)
            {
                int total = 0;
                foreach (var r in rings) total += r.Count;
                double phase = turns - Math.Floor(turns); // 0..1
                // triangle wave: 0 -> 1 (phase 0..0.5) then 1 -> 0 (0.5..1)
                double tri = phase < 0.5 ? phase * 2 : (1 - phase) * 2;
                // sweep offset ranges -1..1 across the line half-width
                int n = 0;
                for (int i = 0; i < total; i++)
                {
                    // even x-position for icon i, centered, shifted by the ping-pong
                    double baseFrac = total > 1 ? (2.0 * (i + 0.5) / total - 1) : 0; // -1..1
                    double x = lineHalfWidth * baseFrac + lineHalfWidth * tri * 0.35;
                    fx[n] = (float)(centerX + x);
                    fy[n] = (float)centerY;
                    n++;
                }
                return;
            }

            int index = 0;
            for (int layer = 0; layer < rings.Count; layer++)
            {
                Ring ring = rings[layer];
                double ringTurns = mode == RotationMode.CounterRotating && layer == 1 ? -turns : turns;
                for (int icon = 0; icon < ring.Count; icon++)
                {
                    double position = ringTurns + (icon + (layer % 2) * 0.5) / ring.Count;
                    double px, py;
                    ring.PointAt(position, out px, out py);
                    fx[index] = (float)(centerX + px * cosine - py * sine);
                    fy[index] = (float)(centerY + px * sine + py * cosine);
                    index++;
                }
            }
        }

        private sealed class Ring
        {
            private const int Samples = 256;
            private readonly double[] distance = new double[Samples + 1];
            internal readonly double X;
            internal readonly double Y;
            internal int Count;
            private readonly OrbitShape ringShape;
            private readonly double ringTilt;
            internal double Length { get { return distance[Samples]; } }

            internal Ring(double x, double y, OrbitShape shape)
            {
                X = x;
                Y = y;
                ringShape = shape;
                ringTilt = shape == OrbitShape.ObliqueLeft ? -0.5 :
                           shape == OrbitShape.ObliqueRight ? 0.5 : 0;
                // Seed the distance table at the curve's true angle=0 point (not the
                // bogus (x,0) start), then walk one full lap. An off-by-seed here skewed
                // the arc-length table and made PointAt cluster icons near the seam.
                double ax0, ay0;
                ShapePoint(shape, x, y, 0, ringTilt, out ax0, out ay0);
                double previousX = ax0;
                double previousY = ay0;
                for (int i = 1; i <= Samples; i++)
                {
                    double angle = 2 * Math.PI * i / Samples;
                    double nx, ny;
                    ShapePoint(shape, x, y, angle, ringTilt, out nx, out ny);
                    double dx = nx - previousX;
                    double dy = ny - previousY;
                    distance[i] = distance[i - 1] + Math.Sqrt(dx * dx + dy * dy);
                    previousX = nx;
                    previousY = ny;
                }
            }

            internal void PointAt(double turns, out double px, out double py)
            {
                double frac = turns - Math.Floor(turns);
                double length = frac * Length;
                int upper = Array.BinarySearch(distance, length);
                double sample;
                if (upper >= 0)
                    sample = upper * 1.0 / Samples;
                else
                {
                    upper = ~upper;
                    double fraction = (length - distance[upper - 1]) / (distance[upper] - distance[upper - 1]);
                    sample = (upper - 1 + fraction) * 1.0 / Samples;
                }
                double angle = sample * 2 * Math.PI;
                ShapePoint(ringShape, X, Y, angle, ringTilt, out px, out py);
            }
        }
    }
}
