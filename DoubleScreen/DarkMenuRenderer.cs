using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace DoubleScreen
{
    /// <summary>Draws the tray menu in the same dark colors as Theme.xaml.</summary>
    internal sealed class DarkMenuRenderer : ToolStripProfessionalRenderer
    {
        private static readonly Color Back = Color.FromArgb(0x23, 0x28, 0x2D);
        private static readonly Color Hover = Color.FromArgb(0x3A, 0x43, 0x4B);
        private static readonly Color Line = Color.FromArgb(0x4A, 0x54, 0x5D);
        private static readonly Color Ink = Color.FromArgb(0xE6, 0xE9, 0xEC);
        private static readonly Color Muted = Color.FromArgb(0xA0, 0xAA, 0xB3);
        private static readonly Color Check = Color.FromArgb(0x45, 0xC4, 0x8A);

        public DarkMenuRenderer() : base(new Colors()) { RoundedEdges = false; }

        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            bool hot = e.Item.Selected && e.Item.Enabled;
            using (var b = new SolidBrush(hot ? Hover : Back)) e.Graphics.FillRectangle(b, new Rectangle(Point.Empty, e.Item.Size));
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            // Drawn here because the base class forces the system gray on disabled items, too dim on a dark background.
            TextRenderer.DrawText(e.Graphics, e.Text, e.TextFont, e.TextRectangle, e.Item.Enabled ? Ink : Muted, e.TextFormat);
        }

        protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
        {
            Rectangle r = e.ImageRectangle;
            float u = r.Height / 16f;
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (var pen = new Pen(Check, 2 * u))
                e.Graphics.DrawLines(pen, new[]
                {
                    new PointF(r.X + 3 * u, r.Y + 8 * u), new PointF(r.X + 7 * u, r.Y + 12 * u), new PointF(r.X + 13 * u, r.Y + 4 * u)
                });
        }

        private sealed class Colors : ProfessionalColorTable
        {
            public override Color ToolStripDropDownBackground { get { return Back; } }
            public override Color ImageMarginGradientBegin { get { return Back; } }
            public override Color ImageMarginGradientMiddle { get { return Back; } }
            public override Color ImageMarginGradientEnd { get { return Back; } }
            public override Color MenuBorder { get { return Line; } }
            public override Color SeparatorDark { get { return Line; } }
            public override Color SeparatorLight { get { return Back; } }
        }
    }
}
