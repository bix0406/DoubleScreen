using System;
using System.Runtime.InteropServices;

namespace DoubleScreen.Input
{
    /// <summary>
    /// Keeps the controlled PC from going to sleep, which Windows does sooner while it is locked. A sleeping PC has no network, so
    /// nothing sent from the other PC could wake it. The screen may still turn off, except while the PC is being controlled.
    /// </summary>
    internal sealed class KeepAwake : IDisposable
    {
        private const int DisplayRequired = 0, SystemRequired = 1, ExecutionRequired = 3;

        private readonly object _gate = new object();
        private IntPtr _request;
        private bool _display;

        public KeepAwake()
        {
            // The reason is shown by "powercfg /requests".
            var reason = new REASON_CONTEXT { Flags = 1, Reason = "Controlled from another PC" };
            _request = PowerCreateRequest(ref reason);
            if (_request == new IntPtr(-1)) _request = IntPtr.Zero;
            if (_request == IntPtr.Zero || !PowerSetRequest(_request, SystemRequired))
                Log.Write("Could not keep this PC awake, error " + Marshal.GetLastWin32Error());
            // For PCs that stay half awake while "sleeping": there Windows would suspend this program.
            if (_request != IntPtr.Zero) PowerSetRequest(_request, ExecutionRequired);
        }

        /// <summary>True while the other PC is in control.</summary>
        public void KeepScreenOn(bool on)
        {
            lock (_gate)
            {
                if (_request == IntPtr.Zero || on == _display) return;
                _display = on;
                if (on) PowerSetRequest(_request, DisplayRequired); else PowerClearRequest(_request, DisplayRequired);
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_request != IntPtr.Zero) Native.CloseHandle(_request); // ends its requests too
                _request = IntPtr.Zero;
            }
        }

        // The native structure ends in a union that is larger than the one pointer used here.
        [StructLayout(LayoutKind.Sequential)]
        private struct REASON_CONTEXT
        {
            public uint Version, Flags;
            [MarshalAs(UnmanagedType.LPWStr)] public string Reason;
            public IntPtr Unused1, Unused2;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr PowerCreateRequest(ref REASON_CONTEXT reason);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool PowerSetRequest(IntPtr request, int type);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool PowerClearRequest(IntPtr request, int type);
    }
}
