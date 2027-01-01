using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace DoubleScreen.Input
{
    /// <summary>
    /// Windows shows the password screen, UAC prompts and some screen savers on desktops of their own. Input only reaches the one that is
    /// showing, and only from a thread that belongs to it. Only System may join the desktop of the password screen.
    /// </summary>
    internal static class InputDesktop
    {
        private const string PasswordDesktop = "Winlogon"; // also used by UAC prompts
        private const int LockedForMs = 250;

        [ThreadStatic] private static IntPtr _joined;
        private static int _lockedAt;
        private static bool _locked;

        /// <summary>
        /// True when the showing desktop is not the one of this thread. By name, because a program that runs as administrator may be
        /// allowed to open the other desktop and still not reach it.
        /// </summary>
        public static bool IsElsewhere
        {
            get
            {
                const uint DESKTOP_READOBJECTS = 1;
                IntPtr showing = OpenInputDesktop(0, false, DESKTOP_READOBJECTS);
                if (showing == IntPtr.Zero) return true;
                try { return NameOf(showing) != Current; }
                finally { CloseDesktop(showing); }
            }
        }

        /// <summary>Name of the desktop this thread belongs to.</summary>
        public static string Current { get { return NameOf(GetThreadDesktop(GetCurrentThreadId())); } }

        /// <summary>Moves this thread to the showing desktop. The thread must not have windows or hooks.</summary>
        /// <returns>Null, or what went wrong.</returns>
        public static string Join()
        {
            const uint GENERIC_ALL = 0x10000000;
            IntPtr showing = OpenInputDesktop(0, false, GENERIC_ALL);
            if (showing == IntPtr.Zero) return "Could not open the showing desktop: " + new Win32Exception().Message;
            if (NameOf(showing) == Current) { CloseDesktop(showing); return null; }
            if (!SetThreadDesktop(showing))
            {
                string problem = "Could not join the showing desktop: " + new Win32Exception().Message;
                CloseDesktop(showing);
                return problem;
            }
            if (_joined != IntPtr.Zero) CloseDesktop(_joined);
            _joined = showing;
            return null;
        }

        /// <summary>
        /// True if this thread is on the desktop of the password screen because the PC is locked, and not because of a UAC prompt.
        /// </summary>
        public static bool IsPasswordScreen { get { return Current == PasswordDesktop && IsLocked; } }

        /// <summary>Asking Windows takes too long for every pointer move, so "yes" is remembered for a moment. "No" never is.</summary>
        private static bool IsLocked
        {
            get
            {
                if (_locked && unchecked(Environment.TickCount - _lockedAt) < LockedForMs) return true;
                _locked = LockState() == 0;
                _lockedAt = Environment.TickCount;
                return _locked;
            }
        }

        /// <summary>0 if this session is locked, 1 if not, -1 if unknown.</summary>
        internal static int LockState()
        {
            const int CurrentSession = -1, WTSSessionInfoEx = 25, FlagsOffset = 16;
            IntPtr info;
            int size;
            if (!WTSQuerySessionInformation(IntPtr.Zero, CurrentSession, WTSSessionInfoEx, out info, out size)) return -1;
            try { return size >= FlagsOffset + 4 && Marshal.ReadInt32(info) == 1 ? Marshal.ReadInt32(info, FlagsOffset) : -1; }
            finally { WTSFreeMemory(info); }
        }

        private static string NameOf(IntPtr desktop)
        {
            const int UOI_NAME = 2;
            var name = new StringBuilder(256);
            int needed;
            return GetUserObjectInformation(desktop, UOI_NAME, name, name.Capacity * 2, out needed) ? name.ToString() : "";
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);
        [DllImport("user32.dll")]
        private static extern bool CloseDesktop(IntPtr desktop);
        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetThreadDesktop(IntPtr desktop);
        [DllImport("user32.dll")]
        private static extern IntPtr GetThreadDesktop(uint thread);
        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentThreadId();
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern bool GetUserObjectInformation(IntPtr handle, int index, StringBuilder name, int bytes, out int needed);
        [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode, EntryPoint = "WTSQuerySessionInformationW")]
        private static extern bool WTSQuerySessionInformation(IntPtr server, int session, int what, out IntPtr info, out int size);
        [DllImport("wtsapi32.dll")]
        private static extern void WTSFreeMemory(IntPtr memory);
    }
}
