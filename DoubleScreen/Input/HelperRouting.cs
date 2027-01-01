using System;
using System.Collections.Generic;
using DoubleScreen.Core;

namespace DoubleScreen.Input
{
    /// <summary>Tells where input would land. Separate from Windows so routing can be tested.</summary>
    public interface IInputProbe
    {
        /// <summary>Windows shows its password screen, where only System may click and type.</summary>
        bool AtPasswordScreen { get; }
        /// <summary>VMware has the keyboard.</summary>
        bool InFront { get; }
        /// <summary>A VMware window is at this point.</summary>
        bool IsAt(PointI p);
        PointI Cursor { get; }
    }

    public sealed class InputProbe : IInputProbe
    {
        private static readonly HashSet<string> Programs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "vmware.exe", "vmplayer.exe", "vmware-vmx.exe", "vmware-vmx-debug.exe", "vmware-vmx-stats.exe",
            "mksSandbox.exe", "vmware-remotemks.exe", "vmware-kvm.exe"
        };

        // Looking up a program name for every pointer move would be wasteful. Short-lived, as process IDs get reused.
        private readonly Dictionary<int, bool> _known = new Dictionary<int, bool>();
        private int _knownSince;

        /// <summary>Also true for a UAC prompt, which this cannot tell apart. The helper can, and refuses it.</summary>
        public bool AtPasswordScreen { get { return InputDesktop.IsElsewhere; } }

        public bool InFront { get { return IsVmware(Native.GetForegroundWindow()); } }

        public bool IsAt(PointI p) { return IsVmware(Native.WindowFromPoint(new Native.POINT { X = p.X, Y = p.Y })); }

        public PointI Cursor
        {
            get { Native.POINT c; Native.GetCursorPos(out c); return new PointI(c.X, c.Y); }
        }

        private bool IsVmware(IntPtr window)
        {
            int process;
            if (window == IntPtr.Zero || Native.GetWindowThreadProcessId(window, out process) == 0) return false;
            lock (_known)
            {
                if (unchecked(Environment.TickCount - _knownSince) > 1000)
                {
                    _known.Clear();
                    _knownSince = Environment.TickCount;
                }
                bool result;
                if (_known.TryGetValue(process, out result)) return result;
                string path = Native.GetProcessPath(process);
                result = path != null && Programs.Contains(path.Substring(path.LastIndexOf('\\') + 1));
                _known[process] = result;
                return result;
            }
        }
    }

    /// <summary>
    /// The screen of a VMware virtual machine belongs to a process with System rights, and Windows drops input that a normal
    /// program sends there, pointer moves included. The same goes for the password screen of a locked PC. Anything aimed at
    /// those therefore goes through the helper, the rest is injected directly.
    /// </summary>
    public sealed class HelperRouteSink : IInputSink
    {
        private readonly IInputSink _direct;
        private readonly IInputProbe _probe;
        private readonly Func<Message, bool> _helper;
        private readonly Action<bool> _blocked;
        private bool _reported;

        /// <param name="helper">Passes a message to the helper. False when it is not available.</param>
        /// <param name="blocked">Told once when it is needed but not available: true for the password screen, false for VMware.</param>
        public HelperRouteSink(IInputSink direct, IInputProbe probe, Func<Message, bool> helper, Action<bool> blocked)
        {
            _direct = direct; _probe = probe; _helper = helper; _blocked = blocked;
        }

        /// <summary>Tell again if input is still blocked, as the other PC is in control anew.</summary>
        public void Restart() { _reported = false; }

        public void Move(PointI p)
        {
            if (!ViaHelper(() => _probe.InFront || _probe.IsAt(p) || _probe.IsAt(_probe.Cursor), Message.Move(p))) _direct.Move(p);
        }

        public void Button(int button, bool down)
        {
            if (!ViaHelper(() => _probe.InFront || _probe.IsAt(_probe.Cursor), Message.Button(button, down))) _direct.Button(button, down);
        }

        public void Wheel(int delta, bool horizontal)
        {
            if (!ViaHelper(() => _probe.InFront || _probe.IsAt(_probe.Cursor), Message.Wheel(delta, horizontal))) _direct.Wheel(delta, horizontal);
        }

        public void Key(int vk, int scan, KeyFlags flags)
        {
            if (!ViaHelper(() => _probe.InFront, Message.Key(vk, scan, flags))) _direct.Key(vk, scan, flags);
        }

        private bool ViaHelper(Func<bool> vmware, Message m)
        {
            bool password = _probe.AtPasswordScreen;
            if (!password && !vmware()) return false;
            if (_helper(m)) { _reported = false; return true; }
            if (!_reported) _blocked(password);
            _reported = true;
            return false;
        }
    }

    /// <summary>
    /// What the helper itself is willing to inject. It runs with System rights, so it must not become a way for other
    /// programs to drive administrator windows or UAC prompts: clicks and keys are accepted for VMware and for the password
    /// screen of a locked PC only. Moves and releases are harmless.
    /// </summary>
    public sealed class HelperGuardSink : IInputSink
    {
        private readonly IInputSink _target;
        private readonly IInputProbe _probe;
        private readonly Func<bool> _cursorHidden;
        private readonly Action<int, int> _moveBy;
        private PointI _requested, _placed;
        private bool _hasPlaced, _captured;

        public HelperGuardSink(IInputSink target, IInputProbe probe, Func<bool> cursorHidden, Action<int, int> moveBy)
        {
            _target = target; _probe = probe; _cursorHidden = cursorHidden; _moveBy = moveBy;
        }

        public void Move(PointI p)
        {
            // A guest without VMware Tools captures the pointer: VMware hides it, keeps putting it back in the middle and
            // measures the motion. Fixed positions would make the guest's pointer jump, so send the motion instead.
            PointI c = _probe.Cursor;
            bool hidden = _probe.InFront && _cursorHidden();
            bool pulledAway = _hasPlaced && (Math.Abs(c.X - _placed.X) > 2 || Math.Abs(c.Y - _placed.Y) > 2);
            _captured = hidden && (_captured || pulledAway);
            if (_captured) _moveBy(p.X - _requested.X, p.Y - _requested.Y);
            else
            {
                _target.Move(p);
                _placed = p;
                _hasPlaced = true;
            }
            _requested = p;
        }

        public void Button(int button, bool down)
        {
            if (!down || _probe.AtPasswordScreen || _probe.IsAt(_probe.Cursor)) _target.Button(button, down);
        }

        public void Wheel(int delta, bool horizontal)
        {
            if (_probe.AtPasswordScreen || _probe.IsAt(_probe.Cursor)) _target.Wheel(delta, horizontal);
        }

        public void Key(int vk, int scan, KeyFlags flags)
        {
            if ((flags & KeyFlags.Up) != 0 || _probe.AtPasswordScreen || _probe.InFront) _target.Key(vk, scan, flags);
        }
    }
}
