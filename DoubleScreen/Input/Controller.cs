using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using DoubleScreen.Core;
using Message = DoubleScreen.Core.Message;

namespace DoubleScreen.Input
{
    /// <summary>
    /// Runs on the PC that has the keyboard and mouse. Watches input through low-level hooks and, while the pointer
    /// is on the other PC, swallows it here and sends it there. All state lives on one dedicated hook thread, so a
    /// busy UI or network can never make typing lag. Public methods may be called from any thread.
    /// </summary>
    public sealed class Controller : IDisposable
    {
        private enum Owner { Local, Remote, Swallowed }

        private sealed class HeldKey { public int Vk; public int Scan; public KeyFlags Flags; public Owner Owner; }

        private const int LateMs = 300;

        private readonly Side _side;
        private readonly bool _edgeSwitching;
        private readonly Hotkey _hotkey;
        private readonly double _speed;
        private readonly Thread _thread;
        private readonly ManualResetEvent _ready = new ManualResetEvent(false);
        private readonly Native.HookProc _mouseProc, _keyboardProc; // fields keep the delegates alive
        private readonly Native.WinEventProc _desktopProc;

        private CoverWindow _cover;
        private IntPtr _mouseHook, _keyboardHook, _desktopHook;
        private int _lastHookTick = Environment.TickCount;

        private ScreenLayout _local;
        private ScreenLayout _remote;
        private Action<Message> _send;
        private bool _active;
        private double _x, _y;          // pointer position on the other PC
        private bool _maskWanted, _masked; // see Mask
        private bool _visited;          // _x/_y hold a position from an earlier visit
        private int _leftAt = Environment.TickCount - LateMs; // when control last came back here
        private PointI _home;           // where the pointer goes when it comes back here
        private readonly Dictionary<int, HeldKey> _keys = new Dictionary<int, HeldKey>();
        private readonly Owner?[] _buttons = new Owner?[5];

        /// <summary>Raised on the hook thread when control moves to (true) or back from (false) the other PC.</summary>
        public event Action<bool> ActiveChanged;

        /// <summary>Raised on the hook thread when a Win key goes down for the other PC (true), and when that is over (false).</summary>
        public event Action<bool> WinHeld;

        /// <summary>Raised on the hook thread when Win+L for the other PC locked this one as well.</summary>
        public event Action LockedToo;

        public Controller(Side side, bool edgeSwitching, Hotkey hotkey, double speed)
        {
            _side = side; _edgeSwitching = edgeSwitching; _hotkey = hotkey; _speed = speed;
            _mouseProc = MouseHook;
            _keyboardProc = KeyboardHook;
            _desktopProc = (h, e, w, o, c, t, ms) => OnDesktopSwitch();
            _thread = new Thread(Run) { IsBackground = true, Name = "Input hooks", Priority = ThreadPriority.Highest };
            _thread.SetApartmentState(ApartmentState.STA);
            _thread.Start();
            _ready.WaitOne();
        }

        /// <summary>Call with the other PC's screens when it connects, and with nulls when it goes away.</summary>
        public void SetRemote(ScreenLayout layout, Action<Message> send)
        {
            Post(() =>
            {
                if (layout == null && _active) Deactivate();
                _remote = layout;
                _send = send;
                _visited = false;
            });
        }

        public void UpdateRemoteScreens(ScreenLayout layout)
        {
            Post(() =>
            {
                if (_remote == null) return;
                _remote = layout;
                if (!_active) return;
                PointI p = layout.Clamp((int)_x, (int)_y);
                _x = p.X; _y = p.Y;
                _send(Message.Move(p));
            });
        }

        public void UpdateLocalScreens()
        {
            Post(() => { _local = Native.GetScreens(); if (_active) Park(); });
        }

        public void Toggle() { Post(ToggleNow); }

        private void Post(Action action)
        {
            try { _cover.BeginInvoke(action); }
            catch (InvalidOperationException) { } // already shut down
        }

        private void Run()
        {
            _local = Native.GetScreens();
            _cover = new CoverWindow();
            IntPtr unused = _cover.Handle; // create it now so BeginInvoke works
            InstallHooks();
            _desktopHook = Native.SetWinEventHook(Native.EVENT_SYSTEM_DESKTOPSWITCH, Native.EVENT_SYSTEM_DESKTOPSWITCH,
                IntPtr.Zero, _desktopProc, 0, 0, 0);
            var watchdog = new System.Windows.Forms.Timer { Interval = 1000 };
            watchdog.Tick += (s, e) => CheckHooks();
            watchdog.Start();
            _ready.Set();
            Application.Run();
            watchdog.Dispose();
            if (_active) Deactivate();
            Mask();
            RemoveHooks();
            Native.UnhookWinEvent(_desktopHook);
            _cover.Dispose();
        }

        private void InstallHooks()
        {
            IntPtr module = Native.GetModuleHandle(null);
            _mouseHook = Native.SetWindowsHookEx(Native.WH_MOUSE_LL, _mouseProc, module, 0);
            _keyboardHook = Native.SetWindowsHookEx(Native.WH_KEYBOARD_LL, _keyboardProc, module, 0);
            if (_mouseHook == IntPtr.Zero || _keyboardHook == IntPtr.Zero)
                Log.Write("Could not install input hooks, error " + Marshal.GetLastWin32Error());
        }

        private void RemoveHooks()
        {
            Native.UnhookWindowsHookEx(_mouseHook);
            Native.UnhookWindowsHookEx(_keyboardHook);
        }

        /// <summary>Windows silently drops a hook that once answered too slowly. Notice input we never saw and hook again.</summary>
        private void CheckHooks()
        {
            if (_active && InputDesktop.IsElsewhere) OnDesktopSwitch();
            Mask(); // again, if Windows did not take it before
            var info = new Native.LASTINPUTINFO { Size = Marshal.SizeOf(typeof(Native.LASTINPUTINFO)) };
            if (!Native.GetLastInputInfo(ref info) || unchecked(info.Time - _lastHookTick) < 2000) return;
            _lastHookTick = Environment.TickCount;
            RemoveHooks();
            InstallHooks();
        }

        /// <summary>Lock screen, Ctrl+Alt+Del or a UAC prompt: key releases there are invisible to us, so start clean.</summary>
        private void OnDesktopSwitch()
        {
            if (_active)
            {
                // Without the helper Win+L locks this PC, possibly before its L got here. It was meant for the other PC.
                bool win = false, l = false, other = false;
                foreach (var k in _keys.Values)
                    if (k.Owner != Owner.Remote) other = true; else if (IsWin(k.Vk)) win = true; else if (k.Vk == Native.VK_L) l = true; else other = true;
                bool lockedToo = win && !other;
                if (lockedToo && !l)
                {
                    const int ScanL = 0x26;
                    _send(Message.Key(Native.VK_L, ScanL, KeyFlags.None));
                    _send(Message.Key(Native.VK_L, ScanL, KeyFlags.Up));
                }
                if (lockedToo) Log.Write("Win+L locked this PC too (shortcut seen: " + l + ", disguised: " + _masked + ")");
                Deactivate();
                var h = LockedToo;
                if (lockedToo && h != null) ThreadPool.QueueUserWorkItem(_ => h());
            }
            _keys.Clear();
            Array.Clear(_buttons, 0, _buttons.Length);
        }

        private static bool IsWin(int vk) { return vk == Native.VK_LWIN || vk == Native.VK_RWIN; }

        /// <summary>
        /// Windows checks for Win+L before the hook can swallow it, but not for Ctrl+Win+L. So while Win is held for the other PC,
        /// this PC is made to believe that Ctrl is held as well.
        /// </summary>
        private void Mask()
        {
            if (_maskWanted == _masked) return;
            if (Native.SendKey(Native.VK_LCONTROL, 0x1D, _maskWanted ? KeyFlags.None : KeyFlags.Up)) _masked = _maskWanted;
        }

        private void RaiseWinHeld(bool held)
        {
            _maskWanted = held;
            Post(Mask); // never send input from inside a hook callback
            var h = WinHeld;
            if (h != null) h(held);
        }

        private void ToggleNow()
        {
            if (_active) { Deactivate(); return; }
            if (_remote == null) return;
            Native.POINT c;
            Native.GetCursorPos(out c);
            _home = new PointI(c.X, c.Y);
            PointI p = _visited ? _remote.Clamp((int)_x, (int)_y) : _remote.Center;
            Activate(p);
        }

        private void Activate(PointI entry)
        {
            _active = true;
            _visited = true;
            _x = entry.X; _y = entry.Y;
            // Forget local keys whose release we missed (for example while an elevated window had focus).
            var stale = new List<int>();
            foreach (var k in _keys)
                if (k.Value.Owner == Owner.Local && Native.GetAsyncKeyState(k.Value.Vk) >= 0) stale.Add(k.Key);
            foreach (int id in stale) _keys.Remove(id);

            _send(Message.Enter(entry));
            Post(Park);
            RaiseActive(true);
        }

        private void Deactivate()
        {
            _active = false;
            _leftAt = Environment.TickCount;
            RaiseWinHeld(false);
            // The other PC releases everything when told to leave; only the matching releases here are left to hide.
            _send(Message.Leave());
            foreach (var k in _keys.Values) if (k.Owner == Owner.Remote) k.Owner = Owner.Swallowed;
            for (int i = 0; i < _buttons.Length; i++) if (_buttons[i] == Owner.Remote) _buttons[i] = Owner.Swallowed;
            Native.MoveCursor(_local, _local.Clamp(_home.X, _home.Y));
            _cover.Hide();
            RaiseActive(false);
        }

        /// <summary>
        /// While the other PC is in use, the real cursor sits hidden mid-screen: movement is measured from there,
        /// so it needs room in every direction.
        /// </summary>
        private void Park()
        {
            if (!_active) return;
            PointI c = _local.Center;
            _cover.ShowAt(c);
            Native.MoveCursor(_local, c);
        }

        private void RaiseActive(bool active)
        {
            var h = ActiveChanged;
            if (h != null) ThreadPool.QueueUserWorkItem(_ => h(active));
        }

        private IntPtr MouseHook(int code, IntPtr wParam, IntPtr lParam)
        {
            if (code >= 0)
            {
                _lastHookTick = Environment.TickCount;
                var m = (Native.MSLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(Native.MSLLHOOKSTRUCT));
                if (m.ExtraInfo != Native.Signature)
                {
                    try { if (OnMouse((int)wParam, m)) return new IntPtr(1); }
                    catch (Exception ex) { Log.Write("Mouse hook: " + ex); }
                }
            }
            return Native.CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
        }

        /// <returns>True to keep the event from this PC.</returns>
        private bool OnMouse(int message, Native.MSLLHOOKSTRUCT m)
        {
            switch (message)
            {
                case Native.WM_MOUSEMOVE: return OnMove(m.Point);
                case Native.WM_LBUTTONDOWN: return OnButton(0, true);
                case Native.WM_LBUTTONUP: return OnButton(0, false);
                case Native.WM_RBUTTONDOWN: return OnButton(1, true);
                case Native.WM_RBUTTONUP: return OnButton(1, false);
                case Native.WM_MBUTTONDOWN: return OnButton(2, true);
                case Native.WM_MBUTTONUP: return OnButton(2, false);
                case Native.WM_XBUTTONDOWN: return OnButton(2 + (m.MouseData >> 16), true);
                case Native.WM_XBUTTONUP: return OnButton(2 + (m.MouseData >> 16), false);
                case Native.WM_MOUSEWHEEL:
                case Native.WM_MOUSEHWHEEL:
                    if (_active) _send(Message.Wheel(m.MouseData >> 16, message == Native.WM_MOUSEHWHEEL));
                    return _active;
            }
            return _active;
        }

        private bool OnMove(Native.POINT p)
        {
            if (!_active)
            {
                if (IsLate(p)) return true;
                if (!_edgeSwitching || _remote == null || Native.AnyMouseButtonDown() || !_local.IsPast(_side, p.X, p.Y)) return false;
                _home = _local.EntryPoint(_side, _local.FractionAlong(_side, p.X, p.Y));
                Activate(_remote.EntryPoint(ScreenLayout.Opposite(_side), _local.FractionAlong(_side, p.X, p.Y)));
                return true;
            }

            // The cursor has not moved yet when the hook runs, and never will, so the difference is this event's motion.
            Native.POINT c;
            Native.GetCursorPos(out c);
            double x = _x + (p.X - c.X) * _speed, y = _y + (p.Y - c.Y) * _speed;
            int px = (int)Math.Floor(x), py = (int)Math.Floor(y);
            Side back = ScreenLayout.Opposite(_side);
            if (_edgeSwitching && !DraggingOnRemote() && _remote.IsPast(back, px, py))
            {
                _home = _local.EntryPoint(_side, _remote.FractionAlong(back, px, py));
                // Never move the cursor from inside its own hook callback.
                Post(() => { if (_active) Deactivate(); });
                return true;
            }
            PointI q = _remote.Clamp(px, py);
            _x = q.X == px ? x : q.X;
            _y = q.Y == py ? y : q.Y;
            _send(Message.Move(q));
            return true;
        }

        /// <summary>
        /// Movement that was already on its way when control came back is measured from the parked cursor, and would
        /// throw the pointer to the middle of the screen.
        /// </summary>
        private bool IsLate(Native.POINT p)
        {
            if (unchecked(Environment.TickCount - _leftAt) >= LateMs) return false;
            Native.POINT c;
            Native.GetCursorPos(out c);
            PointI parked = _local.Center;
            // Equal when this arrives before the cursor has been moved away from there.
            return Math.Abs(p.X - parked.X) + Math.Abs(p.Y - parked.Y) <= Math.Abs(p.X - c.X) + Math.Abs(p.Y - c.Y);
        }

        private bool DraggingOnRemote()
        {
            foreach (var b in _buttons) if (b == Owner.Remote) return true;
            return false;
        }

        /// <summary>A release always goes to the PC that got the press, even if control moved in between.</summary>
        private bool OnButton(int button, bool down)
        {
            if (button < 0 || button >= _buttons.Length) return _active;
            Owner owner = down ? (_active ? Owner.Remote : Owner.Local) : _buttons[button] ?? (_active ? Owner.Swallowed : Owner.Local);
            _buttons[button] = down ? owner : (Owner?)null;
            if (owner == Owner.Remote) _send(Message.Button(button, down));
            return owner != Owner.Local;
        }

        private IntPtr KeyboardHook(int code, IntPtr wParam, IntPtr lParam)
        {
            if (code >= 0)
            {
                _lastHookTick = Environment.TickCount;
                var k = (Native.KBDLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(Native.KBDLLHOOKSTRUCT));
                if (k.ExtraInfo != Native.Signature)
                {
                    int msg = (int)wParam;
                    try { if (OnKey(k, msg == Native.WM_KEYDOWN || msg == Native.WM_SYSKEYDOWN)) return new IntPtr(1); }
                    catch (Exception ex) { Log.Write("Keyboard hook: " + ex); }
                }
            }
            return Native.CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
        }

        private bool OnKey(Native.KBDLLHOOKSTRUCT k, bool down)
        {
            // Windows invents extra Ctrl/Shift events for AltGr and the numpad, marked by a scan code above 0xFF.
            // The other PC invents its own, so these must not be sent.
            if (k.ScanCode > 0xFF && k.VkCode != Native.VK_PACKET) return _active;

            // Windows calls right Shift extended, but sent back like that it is no key at all.
            KeyFlags flags = (k.Flags & Native.LLKHF_EXTENDED) != 0 && k.VkCode != Native.VK_RSHIFT ? KeyFlags.Extended : KeyFlags.None;
            // By scan code, because a numpad key changes its virtual key when Shift is pressed in between.
            int id = k.VkCode == Native.VK_PACKET ? 0x2000000 | k.ScanCode : k.ScanCode == 0 ? 0x1000000 | k.VkCode : k.ScanCode | ((int)flags << 16);
            HeldKey held;
            _keys.TryGetValue(id, out held);

            if (!down)
            {
                _keys.Remove(id);
                if (held == null) return _active;
                if (held.Owner == Owner.Remote) _send(Message.Key(k.VkCode, k.ScanCode, flags | KeyFlags.Up));
                if (IsWin(k.VkCode)) RaiseWinHeld(false);
                return held.Owner != Owner.Local;
            }

            if (held == null)
            {
                if (IsHotkey(k.VkCode))
                {
                    _keys[id] = new HeldKey { Vk = k.VkCode, Scan = k.ScanCode, Flags = flags, Owner = Owner.Swallowed };
                    Post(ToggleNow);
                    return true;
                }
                held = new HeldKey { Vk = k.VkCode, Scan = k.ScanCode, Flags = flags, Owner = _active ? Owner.Remote : Owner.Local };
                _keys[id] = held;
                if (_active && IsWin(k.VkCode)) RaiseWinHeld(true);
            }
            if (held.Owner == Owner.Remote) _send(Message.Key(k.VkCode, k.ScanCode, flags));
            return held.Owner != Owner.Local;
        }

        private bool IsHotkey(int vk)
        {
            return _hotkey != null && _remote != null && vk == _hotkey.Vk &&
                   _hotkey.Ctrl == (IsDown(Native.VK_LCONTROL) || IsDown(Native.VK_RCONTROL)) &&
                   _hotkey.Alt == (IsDown(Native.VK_LMENU) || IsDown(Native.VK_RMENU)) &&
                   _hotkey.Shift == (IsDown(Native.VK_LSHIFT) || IsDown(Native.VK_RSHIFT)) &&
                   _hotkey.Win == (IsDown(Native.VK_LWIN) || IsDown(Native.VK_RWIN));
        }

        /// <summary>Swallowed keys never reach Windows' own key state, so combine it with what the hook has seen.</summary>
        private bool IsDown(int vk)
        {
            if (!(_masked && vk == Native.VK_LCONTROL) && Native.GetAsyncKeyState(vk) < 0) return true;
            foreach (var k in _keys.Values) if (k.Vk == vk && k.Owner != Owner.Local) return true;
            return false;
        }

        public void Dispose()
        {
            Post(Application.ExitThread);
            _thread.Join(2000);
        }

        /// <summary>A few nearly transparent pixels under the parked cursor that hide it.</summary>
        private sealed class CoverWindow : Form
        {
            private const int WM_SETCURSOR = 0x20;

            public CoverWindow()
            {
                FormBorderStyle = FormBorderStyle.None;
                ShowInTaskbar = false;
                StartPosition = FormStartPosition.Manual;
                AutoScaleMode = AutoScaleMode.None;
                TopMost = true;
                Opacity = 0.01;
                BackColor = Color.Black;
                Size = new Size(16, 16);
            }

            protected override bool ShowWithoutActivation { get { return true; } }

            protected override CreateParams CreateParams
            {
                get
                {
                    const int WS_EX_TOOLWINDOW = 0x80, WS_EX_NOACTIVATE = 0x08000000, WS_EX_TOPMOST = 8;
                    CreateParams p = base.CreateParams;
                    p.ExStyle |= WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TOPMOST;
                    return p;
                }
            }

            public void ShowAt(PointI p)
            {
                Location = new Point(p.X - 8, p.Y - 8);
                Show();
            }

            protected override void WndProc(ref System.Windows.Forms.Message m)
            {
                if (m.Msg == WM_SETCURSOR)
                {
                    Native.SetCursor(IntPtr.Zero);
                    m.Result = new IntPtr(1);
                    return;
                }
                base.WndProc(ref m);
            }
        }
    }
}
