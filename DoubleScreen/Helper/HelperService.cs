using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.ServiceProcess;
using System.Threading;
using DoubleScreen.Core;
using DoubleScreen.Input;

namespace DoubleScreen.Helper
{
    /// <summary>
    /// The installed Windows service. A service cannot reach the desktop itself, so it keeps one helper process, with its
    /// own System rights, running on the desktop of whoever is logged on at the PC.
    /// </summary>
    internal sealed class HelperService : ServiceBase
    {
        private readonly ManualResetEvent _stop = new ManualResetEvent(false);
        private Thread _thread;

        public HelperService() { ServiceName = HelperInstaller.ServiceName; }

        protected override void OnStart(string[] args)
        {
            _thread = new Thread(Watch) { IsBackground = true };
            _thread.Start();
        }

        protected override void OnStop()
        {
            _stop.Set();
            _thread.Join(10000);
        }

        private void Watch()
        {
            Process helper = null;
            uint helperSession = 0;
            string helperUser = null, lastError = null;
            do
            {
                try
                {
                    uint session = WTSGetActiveConsoleSessionId();
                    string user = UserOf(session);
                    if (helper != null && (helper.HasExited || session != helperSession || user != helperUser))
                    {
                        End(helper, helperUser);
                        helper = null;
                    }
                    if (helper == null && user != null)
                    {
                        LockKeyPolicy.Set(user, false); // in case the power went at the wrong moment
                        helper = Launch(session, user);
                        helperSession = session;
                        helperUser = user;
                        Log.Write("Helper started in session " + session);
                    }
                    lastError = null;
                }
                catch (Exception ex)
                {
                    if (ex.Message != lastError) Log.Write("Service: " + ex.Message);
                    lastError = ex.Message;
                }
            } while (!_stop.WaitOne(2000));
            if (helper != null) End(helper, helperUser);
        }

        private static void End(Process helper, string user)
        {
            try
            {
                if (!helper.HasExited) helper.Kill();
                helper.WaitForExit(5000);
            }
            catch (InvalidOperationException) { }
            catch (Win32Exception) { } // already ending
            helper.Dispose();
            LockKeyPolicy.Set(user, false); // it had no chance to do this itself
        }

        /// <summary>The account logged on in a session, or null at the sign-in screen.</summary>
        private static string UserOf(uint session)
        {
            IntPtr token;
            if (session == 0xFFFFFFFF || !WTSQueryUserToken(session, out token)) return null;
            try { using (var id = new WindowsIdentity(token)) return id.User.Value; }
            finally { Native.CloseHandle(token); }
        }

        private static Process Launch(uint session, string user)
        {
            const uint TOKEN_ALL_ACCESS = 0xF01FF;
            const int SecurityImpersonation = 2, TokenPrimary = 1, TokenSessionId = 12;
            IntPtr mine, copy;
            if (!OpenProcessToken(Process.GetCurrentProcess().Handle, TOKEN_ALL_ACCESS, out mine)) throw new Win32Exception();
            try
            {
                if (!DuplicateTokenEx(mine, TOKEN_ALL_ACCESS, IntPtr.Zero, SecurityImpersonation, TokenPrimary, out copy)) throw new Win32Exception();
            }
            finally { Native.CloseHandle(mine); }
            try
            {
                if (!SetTokenInformation(copy, TokenSessionId, ref session, sizeof(uint))) throw new Win32Exception();
                string program = Assembly.GetExecutingAssembly().Location;
                var start = new STARTUPINFO { Size = Marshal.SizeOf(typeof(STARTUPINFO)), Desktop = @"winsta0\default" };
                PROCESS_INFORMATION info;
                string command = "\"" + program + "\" --input-helper " + user + " " + Process.GetCurrentProcess().Id;
                if (!CreateProcessAsUser(copy, program, new System.Text.StringBuilder(command), IntPtr.Zero, IntPtr.Zero, false, 0, IntPtr.Zero,
                    Path.GetDirectoryName(program), ref start, out info)) throw new Win32Exception();
                try { return Process.GetProcessById(info.ProcessId); }
                finally { Native.CloseHandle(info.Thread); Native.CloseHandle(info.Process); }
            }
            finally { Native.CloseHandle(copy); }
        }

        /// <summary>The helper process: --input-helper USER-SID SERVICE-PROCESS-ID</summary>
        public static int RunHelper(string[] args)
        {
            if (args.Length != 3) return 1;
            var user = new SecurityIdentifier(args[1]);
            Process service = Process.GetProcessById(int.Parse(args[2]));
            var probe = new HelperProbe();
            var sink = new DesktopSink(new HelperGuardSink(new HelperInput(), probe, Native.IsCursorHidden, Native.MoveCursorBy));
            var server = new HelperServer(HelperClient.PipeName, user, sink, () => { sink.Join(); return probe.Cursor; },
                hold => LockKeyPolicy.Set(user.Value, hold), () => sink.HasAccess);
            new Thread(server.Run) { IsBackground = true, Priority = ThreadPriority.AboveNormal }.Start();
            service.WaitForExit(); // never outlive the service
            return 0;
        }

        /// <summary>Follows Windows to the password screen and back before anything is looked at or injected.</summary>
        private sealed class DesktopSink : IInputSink
        {
            private readonly IInputSink _target;
            private string _problem, _reported;

            public DesktopSink(IInputSink target) { _target = target; }

            public bool HasAccess
            {
                get
                {
                    string problem = _problem ?? (Native.SendError == 0 ? null : "Windows refuses input, error " + Native.SendError);
                    if (problem != null && problem != _reported) Log.Write(problem + " (desktop " + InputDesktop.Current + ")");
                    _reported = problem;
                    return problem == null;
                }
            }

            public void Join()
            {
                string before = InputDesktop.Current, problem = InputDesktop.Join(), now = InputDesktop.Current;
                if (now != before) Log.Write("Input now goes to the desktop " + now);
                _problem = problem;
            }

            public void Move(PointI p) { Join(); _target.Move(p); }
            public void Button(int button, bool down) { Join(); _target.Button(button, down); }
            public void Wheel(int delta, bool horizontal) { Join(); _target.Wheel(delta, horizontal); }
            public void Key(int vk, int scan, KeyFlags flags) { Join(); _target.Key(vk, scan, flags); }
        }

        /// <summary>The password screen and UAC prompts share a desktop, and only the first may be used from the other PC.</summary>
        private sealed class HelperProbe : IInputProbe
        {
            private readonly InputProbe _windows = new InputProbe();

            public bool InFront { get { return _windows.InFront; } }
            public bool IsAt(PointI p) { return _windows.IsAt(p); }
            public PointI Cursor { get { return _windows.Cursor; } }

            public bool AtPasswordScreen
            {
                get
                {
                    PointI c = Cursor;
                    return InputDesktop.IsPasswordScreen && !IsPrompt(Native.GetForegroundWindow()) &&
                        !IsPrompt(Native.WindowFromPoint(new Native.POINT { X = c.X, Y = c.Y }));
                }
            }

            private static bool IsPrompt(IntPtr window)
            {
                int process;
                if (window == IntPtr.Zero || Native.GetWindowThreadProcessId(window, out process) == 0) return false;
                string path = Native.GetProcessPath(process);
                return path != null && path.EndsWith(@"\consent.exe", StringComparison.OrdinalIgnoreCase);
            }
        }

        /// <summary>Direct injection that keeps up with display changes without needing a message loop.</summary>
        private sealed class HelperInput : IInputSink
        {
            private readonly WindowsInputSink _windows = new WindowsInputSink();
            private int _checked = Environment.TickCount;

            public void Move(PointI p)
            {
                if (unchecked(Environment.TickCount - _checked) > 1000)
                {
                    _windows.Screens = Native.GetScreens();
                    _checked = Environment.TickCount;
                }
                _windows.Move(p);
            }
            public void Button(int button, bool down) { _windows.Button(button, down); }
            public void Wheel(int delta, bool horizontal) { _windows.Wheel(delta, horizontal); }
            public void Key(int vk, int scan, KeyFlags flags) { _windows.Key(vk, scan, flags); }
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct STARTUPINFO
        {
            public int Size;
            public string Reserved, Desktop, Title;
            public int X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags;
            public short ShowWindow, Reserved2Size;
            public IntPtr Reserved2, StdInput, StdOutput, StdError;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PROCESS_INFORMATION { public IntPtr Process, Thread; public int ProcessId, ThreadId; }

        [DllImport("kernel32.dll")]
        private static extern uint WTSGetActiveConsoleSessionId();
        [DllImport("wtsapi32.dll", SetLastError = true)]
        private static extern bool WTSQueryUserToken(uint session, out IntPtr token);
        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool DuplicateTokenEx(IntPtr token, uint access, IntPtr attributes, int level, int type, out IntPtr copy);
        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool SetTokenInformation(IntPtr token, int what, ref uint value, int size);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CreateProcessAsUser(IntPtr token, string program, System.Text.StringBuilder command, IntPtr processAttributes,
            IntPtr threadAttributes, bool inherit, uint flags, IntPtr environment, string folder, ref STARTUPINFO start, out PROCESS_INFORMATION info);
    }
}
