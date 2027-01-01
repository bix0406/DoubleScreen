using System;
using System.Collections.Generic;
using System.Windows.Input;

namespace DoubleScreen.Input
{
    /// <summary>A key plus modifiers, stored as text such as "Ctrl+Shift+F12".</summary>
    public sealed class Hotkey
    {
        public const string Default = "Ctrl+Shift+F12";
        public bool Ctrl, Alt, Shift, Win;
        public Key Key;

        public int Vk { get { return KeyInterop.VirtualKeyFromKey(Key); } }

        public static Hotkey Parse(string text)
        {
            var h = new Hotkey();
            foreach (string raw in (text ?? "").Split('+'))
            {
                string part = raw.Trim();
                if (part == "Ctrl") h.Ctrl = true;
                else if (part == "Alt") h.Alt = true;
                else if (part == "Shift") h.Shift = true;
                else if (part == "Win") h.Win = true;
                else if (!Enum.TryParse(part, out h.Key)) return null;
            }
            return h.Key == Key.None ? null : h;
        }

        /// <summary>A plain letter as the hotkey would make that letter impossible to type.</summary>
        public bool IsSafe
        {
            get { return Ctrl || Alt || Win || (Key >= Key.F1 && Key <= Key.F24) || Key == Key.Pause || Key == Key.Scroll; }
        }

        public static bool IsModifier(Key key)
        {
            return key == Key.LeftCtrl || key == Key.RightCtrl || key == Key.LeftAlt || key == Key.RightAlt ||
                   key == Key.LeftShift || key == Key.RightShift || key == Key.LWin || key == Key.RWin;
        }

        public override string ToString()
        {
            var parts = new List<string>();
            if (Ctrl) parts.Add("Ctrl");
            if (Alt) parts.Add("Alt");
            if (Shift) parts.Add("Shift");
            if (Win) parts.Add("Win");
            parts.Add(Key.ToString());
            return string.Join("+", parts);
        }
    }
}
