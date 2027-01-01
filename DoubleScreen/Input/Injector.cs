using System;
using System.Collections.Generic;
using DoubleScreen.Core;

namespace DoubleScreen.Input
{
    /// <summary>What the controlled PC does with input. Separate from Windows so it can be tested.</summary>
    public interface IInputSink
    {
        void Move(PointI p);
        void Button(int button, bool down);
        void Wheel(int delta, bool horizontal);
        void Key(int vk, int scan, KeyFlags flags);
    }

    public sealed class WindowsInputSink : IInputSink
    {
        public volatile ScreenLayout Screens = Native.GetScreens();

        public void Move(PointI p)
        {
            var screens = Screens;
            Native.MoveCursor(screens, screens.Clamp(p.X, p.Y));
        }
        public void Button(int button, bool down) { Native.SendButton(button, down); }
        public void Wheel(int delta, bool horizontal) { Native.SendWheel(delta, horizontal); }
        public void Key(int vk, int scan, KeyFlags flags) { Native.SendKey(vk, scan, flags); }
    }

    /// <summary>
    /// Replays messages from the controlling PC and remembers what is held down, so that leaving or losing
    /// the connection never leaves a key or button stuck.
    /// </summary>
    public sealed class Injector
    {
        private const int None = -1;

        private readonly IInputSink _sink;
        private readonly Action _lockPc;
        private readonly object _gate = new object();
        private readonly Dictionary<int, Message> _keys = new Dictionary<int, Message>();
        private readonly bool[] _buttons = new bool[5];
        private int _lockKey = None; // the L of a Win+L that is still held

        public bool Active { get; private set; }

        /// <param name="lockPc">Called for Win+L instead of injecting it. Null injects it like any other key.</param>
        public Injector(IInputSink sink, Action lockPc = null) { _sink = sink; _lockPc = lockPc; }

        /// <returns>True when control started or ended.</returns>
        public bool Handle(Message m)
        {
            lock (_gate)
            {
                if (m.Type == MessageType.Enter)
                {
                    bool was = Active;
                    Active = true;
                    _sink.Move(new PointI(m.A, m.B));
                    return !was;
                }
                if (!Active) return false;
                switch (m.Type)
                {
                    case MessageType.Leave:
                        ReleaseAll();
                        return true;
                    case MessageType.Move:
                        _sink.Move(new PointI(m.A, m.B));
                        break;
                    case MessageType.Button:
                        if (m.A < 0 || m.A >= _buttons.Length) break;
                        _buttons[m.A] = m.B != 0;
                        _sink.Button(m.A, m.B != 0);
                        break;
                    case MessageType.Wheel:
                        _sink.Wheel(m.A, m.B != 0);
                        break;
                    case MessageType.Key:
                        int id = KeyId(m);
                        bool up = (m.C & (int)KeyFlags.Up) != 0;
                        if (id == _lockKey) // its repeats would end up in the password box
                        {
                            if (up) _lockKey = None;
                            break;
                        }
                        if (!up && m.A == Native.VK_L && _lockPc != null && !_keys.ContainsKey(id) && OnlyWinHeld())
                        {
                            _lockKey = id;
                            ReleaseWin();
                            _lockPc();
                            break;
                        }
                        if (up) _keys.Remove(id); else _keys[id] = m;
                        _sink.Key(m.A, m.B, (KeyFlags)m.C);
                        break;
                }
                return false;
            }
        }

        /// <returns>True when this ended control.</returns>
        public bool Reset()
        {
            lock (_gate)
            {
                if (!Active) return false;
                ReleaseAll();
                return true;
            }
        }

        private static bool IsWin(Message k) { return k.A == Native.VK_LWIN || k.A == Native.VK_RWIN; }

        private bool OnlyWinHeld()
        {
            bool win = false;
            foreach (var k in _keys.Values)
            {
                if (k.A >= Native.VK_LSHIFT && k.A <= Native.VK_RMENU) return false;
                win |= IsWin(k);
            }
            return win;
        }

        /// <summary>Before locking, so that Win is not stuck afterwards. The key in between keeps the Start menu from opening.</summary>
        private void ReleaseWin()
        {
            _sink.Key(Native.VK_UNASSIGNED, 0, KeyFlags.None);
            _sink.Key(Native.VK_UNASSIGNED, 0, KeyFlags.Up);
            foreach (int id in new List<int>(_keys.Keys))
            {
                Message k = _keys[id];
                if (!IsWin(k)) continue;
                _sink.Key(k.A, k.B, (KeyFlags)k.C | KeyFlags.Up);
                _keys.Remove(id);
            }
        }

        private void ReleaseAll()
        {
            _lockKey = None;
            foreach (var k in _keys.Values) _sink.Key(k.A, k.B, (KeyFlags)k.C | KeyFlags.Up);
            _keys.Clear();
            for (int i = 0; i < _buttons.Length; i++)
            {
                if (_buttons[i]) _sink.Button(i, false);
                _buttons[i] = false;
            }
            Active = false;
        }

        private static int KeyId(Message m)
        {
            return m.A == Native.VK_PACKET ? 0x2000000 | m.B : m.B == 0 ? 0x1000000 | m.A : m.B | ((m.C & (int)KeyFlags.Extended) << 16);
        }
    }
}
