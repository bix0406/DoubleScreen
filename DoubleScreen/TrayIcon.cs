using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using DoubleScreen.Core;
using DoubleScreen.Input;

namespace DoubleScreen
{
    /// <summary>The notification area icon and its menu.</summary>
    internal sealed class TrayIcon : IDisposable
    {
        private readonly App _app;
        private readonly NotifyIcon _icon;
        private readonly Dictionary<LinkState, Icon> _icons = new Dictionary<LinkState, Icon>();
        private readonly ToolStripMenuItem _status, _switch, _pause, _startup, _admin;
        private LinkState _state = LinkState.Stopped;

        public TrayIcon(App app)
        {
            _app = app;
            foreach (LinkState s in Enum.GetValues(typeof(LinkState))) _icons[s] = Draw(StateColor(s));

            _status = new ToolStripMenuItem("") { Enabled = false };
            _switch = new ToolStripMenuItem("Switch to other PC", null, (s, e) => _app.Engine.ToggleControl());
            _pause = new ToolStripMenuItem("Pause", null, (s, e) => TogglePause());
            _startup = new ToolStripMenuItem("Start with Windows", null, (s, e) => _app.StartsWithWindows = !_app.StartsWithWindows);
            _admin = new ToolStripMenuItem("Restart as administrator", null, (s, e) => _app.RestartAsAdministrator());
            var settings = new ToolStripMenuItem("Settings", null, (s, e) => _app.ShowSettings());
            settings.Font = new Font(settings.Font, FontStyle.Bold);
            var exit = new ToolStripMenuItem("Exit", null, (s, e) => _app.Quit());

            var menu = new ContextMenuStrip { Renderer = new DarkMenuRenderer() };
            menu.Items.AddRange(new ToolStripItem[]
            {
                _status, new ToolStripSeparator(), _switch, _pause, new ToolStripSeparator(),
                settings, _startup, _admin, new ToolStripSeparator(), exit
            });
            menu.Opening += (s, e) => Refresh();

            _icon = new NotifyIcon { ContextMenuStrip = menu, Icon = _icons[LinkState.Stopped], Text = "DoubleScreen", Visible = true };
            _icon.MouseDoubleClick += (s, e) => { if (e.Button == MouseButtons.Left) _app.ShowSettings(); };
        }

        private void Refresh()
        {
            _status.Text = _app.Engine.Status.Text;
            _switch.Visible = _app.Settings.Role == Role.Controller;
            _switch.Enabled = _state == LinkState.Connected;
            _switch.ShortcutKeyDisplayString = _app.Settings.SwitchHotkey;
            _pause.Text = _state == LinkState.Stopped ? "Resume" : "Pause";
            _startup.Checked = _app.StartsWithWindows;
            _admin.Visible = !App.IsElevated;
        }

        private void TogglePause()
        {
            if (_state != LinkState.Stopped) _app.Engine.Stop();
            else if (_app.Settings.Problem() == null) _app.Engine.Start(_app.Settings);
            else _app.ShowSettings();
        }

        public void Update(EngineStatus status)
        {
            _state = status.State;
            _icon.Icon = _icons[status.State];
            string text = "DoubleScreen: " + status.Text;
            _icon.Text = text.Length > 63 ? text.Substring(0, 62) + "\u2026" : text; // Windows allows 63 characters
        }

        public void Notify(string text) { _icon.ShowBalloonTip(10000, "DoubleScreen", text, ToolTipIcon.Warning); }

        public static Color StateColor(LinkState state)
        {
            switch (state)
            {
                case LinkState.Connected: return Color.FromArgb(0x2E, 0xA0, 0x6B);
                case LinkState.InControl: return Color.FromArgb(0xE0, 0x7B, 0x1F);
                case LinkState.Problem: return Color.FromArgb(0xE5, 0x53, 0x4B);
                default: return Color.FromArgb(0x8A, 0x93, 0x9B);
            }
        }

        /// <summary>Two overlapping screens; the front one carries the state color.</summary>
        private static Icon Draw(Color color)
        {
            int size = SystemInformation.SmallIconSize.Width;
            float u = size / 16f;
            using (var bitmap = new Bitmap(size, size))
            {
                using (Graphics g = Graphics.FromImage(bitmap))
                using (var back = new SolidBrush(Color.FromArgb(0xB4, 0xBC, 0xC4)))
                using (var front = new SolidBrush(color))
                using (var gap = new SolidBrush(Color.Transparent))
                {
                    g.SmoothingMode = SmoothingMode.None;
                    g.FillRectangle(back, 0, 1 * u, 11 * u, 8 * u);
                    g.CompositingMode = CompositingMode.SourceCopy;
                    g.FillRectangle(gap, 4 * u, 4 * u, 12 * u, 10 * u);
                    g.FillRectangle(front, 5 * u, 5 * u, 11 * u, 8 * u);
                    g.FillRectangle(front, 8 * u, 14 * u, 5 * u, 1 * u);
                }
                IntPtr handle = bitmap.GetHicon();
                try { using (Icon shared = Icon.FromHandle(handle)) return (Icon)shared.Clone(); }
                finally { Native.DestroyIcon(handle); }
            }
        }

        public void Dispose()
        {
            _icon.Visible = false;
            _icon.Dispose();
            foreach (var i in _icons.Values) i.Dispose();
        }
    }
}
