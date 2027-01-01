using System;
using System.Collections.Generic;

namespace DoubleScreen.Core
{
    public enum Side { Left, Right, Top, Bottom }

    public struct PointI
    {
        public readonly int X;
        public readonly int Y;
        public PointI(int x, int y) { X = x; Y = y; }
        public override string ToString() { return X + "," + Y; }
    }

    /// <summary>A rectangle in physical pixels. Right and Bottom are exclusive.</summary>
    public struct RectI
    {
        public readonly int Left, Top, Right, Bottom;
        public RectI(int left, int top, int right, int bottom) { Left = left; Top = top; Right = right; Bottom = bottom; }
        public int Width { get { return Right - Left; } }
        public int Height { get { return Bottom - Top; } }
        public bool Contains(int x, int y) { return x >= Left && x < Right && y >= Top && y < Bottom; }
        public PointI Clamp(int x, int y)
        {
            return new PointI(Math.Max(Left, Math.Min(Right - 1, x)), Math.Max(Top, Math.Min(Bottom - 1, y)));
        }
    }

    /// <summary>The monitors of one PC, plus the geometry needed to hand the pointer to another PC.</summary>
    public sealed class ScreenLayout
    {
        // How far inside the edge the pointer lands, so a one-pixel tremor does not bounce it straight back.
        private const int EntryInset = 4;

        public readonly RectI[] Monitors;
        public readonly RectI Bounds;

        public ScreenLayout(IList<RectI> monitors)
        {
            if (monitors == null || monitors.Count == 0) throw new ArgumentException("At least one monitor is required.");
            Monitors = new RectI[monitors.Count];
            monitors.CopyTo(Monitors, 0);
            int l = int.MaxValue, t = int.MaxValue, r = int.MinValue, b = int.MinValue;
            foreach (var m in Monitors)
            {
                l = Math.Min(l, m.Left); t = Math.Min(t, m.Top);
                r = Math.Max(r, m.Right); b = Math.Max(b, m.Bottom);
            }
            Bounds = new RectI(l, t, r, b);
        }

        public static Side Opposite(Side side)
        {
            switch (side)
            {
                case Side.Left: return Side.Right;
                case Side.Right: return Side.Left;
                case Side.Top: return Side.Bottom;
                default: return Side.Top;
            }
        }

        /// <summary>True when the point has been pushed beyond the outermost edge on that side.</summary>
        public bool IsPast(Side side, int x, int y)
        {
            switch (side)
            {
                case Side.Left: return x < Bounds.Left;
                case Side.Right: return x >= Bounds.Right;
                case Side.Top: return y < Bounds.Top;
                default: return y >= Bounds.Bottom;
            }
        }

        /// <summary>Nearest point that is really on a monitor (layouts can have gaps).</summary>
        public PointI Clamp(int x, int y)
        {
            return Nearest(Monitors, x, y);
        }

        /// <summary>Position along an edge, from 0 (top/left) to 1 (bottom/right).</summary>
        public double FractionAlong(Side side, int x, int y)
        {
            bool vertical = side == Side.Left || side == Side.Right;
            double f = vertical
                ? (y - Bounds.Top) / (double)Math.Max(1, Bounds.Height - 1)
                : (x - Bounds.Left) / (double)Math.Max(1, Bounds.Width - 1);
            return Math.Max(0, Math.Min(1, f));
        }

        /// <summary>Where the pointer appears when it comes in through the given edge.</summary>
        public PointI EntryPoint(Side edge, double fraction)
        {
            int alongX = Bounds.Left + (int)Math.Round(fraction * (Bounds.Width - 1));
            int alongY = Bounds.Top + (int)Math.Round(fraction * (Bounds.Height - 1));
            var touching = new List<RectI>();
            foreach (var m in Monitors)
            {
                if ((edge == Side.Left && m.Left == Bounds.Left) || (edge == Side.Right && m.Right == Bounds.Right) ||
                    (edge == Side.Top && m.Top == Bounds.Top) || (edge == Side.Bottom && m.Bottom == Bounds.Bottom))
                    touching.Add(m);
            }
            switch (edge)
            {
                case Side.Left: return Nearest(touching, Bounds.Left + EntryInset, alongY);
                case Side.Right: return Nearest(touching, Bounds.Right - 1 - EntryInset, alongY);
                case Side.Top: return Nearest(touching, alongX, Bounds.Top + EntryInset);
                default: return Nearest(touching, alongX, Bounds.Bottom - 1 - EntryInset);
            }
        }

        public PointI Center
        {
            get { return new PointI(Monitors[0].Left + Monitors[0].Width / 2, Monitors[0].Top + Monitors[0].Height / 2); }
        }

        private static PointI Nearest(IList<RectI> rects, int x, int y)
        {
            long best = long.MaxValue;
            var result = new PointI(x, y);
            foreach (var m in rects)
            {
                var p = m.Clamp(x, y);
                long dx = p.X - x, dy = p.Y - y, d = dx * dx + dy * dy;
                if (d < best) { best = d; result = p; }
            }
            return result;
        }
    }
}
