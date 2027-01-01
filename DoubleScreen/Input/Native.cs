using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using DoubleScreen.Core;

namespace DoubleScreen.Input
{
    internal static class Native
    {
        /// <summary>Marks input this app injects, so its own hooks ignore it.</summary>
        public static readonly IntPtr Signature = new IntPtr(0x44534352);

        public const int WH_KEYBOARD_LL = 13, WH_MOUSE_LL = 14;
        public const int WM_KEYDOWN = 0x100, WM_KEYUP = 0x101, WM_SYSKEYDOWN = 0x104, WM_SYSKEYUP = 0x105;
        public const int WM_MOUSEMOVE = 0x200, WM_LBUTTONDOWN = 0x201, WM_LBUTTONUP = 0x202, WM_RBUTTONDOWN = 0x204,
            WM_RBUTTONUP = 0x205, WM_MBUTTONDOWN = 0x207, WM_MBUTTONUP = 0x208, WM_MOUSEWHEEL = 0x20A,
            WM_XBUTTONDOWN = 0x20B, WM_XBUTTONUP = 0x20C, WM_MOUSEHWHEEL = 0x20E;
        public const int LLKHF_EXTENDED = 1;

        public const uint MOUSEEVENTF_MOVE = 0x1, MOUSEEVENTF_LEFTDOWN = 0x2, MOUSEEVENTF_LEFTUP = 0x4, MOUSEEVENTF_RIGHTDOWN = 0x8,
            MOUSEEVENTF_RIGHTUP = 0x10, MOUSEEVENTF_MIDDLEDOWN = 0x20, MOUSEEVENTF_MIDDLEUP = 0x40, MOUSEEVENTF_XDOWN = 0x80,
            MOUSEEVENTF_XUP = 0x100, MOUSEEVENTF_WHEEL = 0x800, MOUSEEVENTF_HWHEEL = 0x1000, MOUSEEVENTF_VIRTUALDESK = 0x4000,
            MOUSEEVENTF_ABSOLUTE = 0x8000;
        public const uint KEYEVENTF_EXTENDEDKEY = 1, KEYEVENTF_KEYUP = 2, KEYEVENTF_UNICODE = 4, KEYEVENTF_SCANCODE = 8;

        public const int VK_PAUSE = 0x13, VK_L = 0x4C, VK_LWIN = 0x5B, VK_RWIN = 0x5C, VK_NUMLOCK = 0x90, VK_LSHIFT = 0xA0, VK_RSHIFT = 0xA1,
            VK_LCONTROL = 0xA2, VK_RCONTROL = 0xA3, VK_LMENU = 0xA4, VK_RMENU = 0xA5, VK_BROWSER_BACK = 0xA6,
            VK_LAUNCH_APP2 = 0xB7, VK_PACKET = 0xE7, VK_UNASSIGNED = 0xE8;

        public const uint EVENT_SYSTEM_DESKTOPSWITCH = 0x20;
        private const int SM_SWAPBUTTON = 23;

        [StructLayout(LayoutKind.Sequential)]
        public struct POINT { public int X, Y; }

        [StructLayout(LayoutKind.Sequential)]
        public struct RECT { public int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        public struct MSLLHOOKSTRUCT { public POINT Point; public int MouseData; public int Flags; public int Time; public IntPtr ExtraInfo; }

        [StructLayout(LayoutKind.Sequential)]
        public struct KBDLLHOOKSTRUCT { public int VkCode; public int ScanCode; public int Flags; public int Time; public IntPtr ExtraInfo; }

        [StructLayout(LayoutKind.Sequential)]
        public struct MOUSEINPUT { public int X, Y; public int MouseData; public uint Flags; public uint Time; public IntPtr ExtraInfo; }

        [StructLayout(LayoutKind.Sequential)]
        public struct KEYBDINPUT { public ushort Vk; public ushort Scan; public uint Flags; public uint Time; public IntPtr ExtraInfo; }

        [StructLayout(LayoutKind.Explicit)]
        public struct INPUTUNION
        {
            [FieldOffset(0)] public MOUSEINPUT Mouse;
            [FieldOffset(0)] public KEYBDINPUT Keyboard;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct INPUT { public uint Type; public INPUTUNION Data; }

        [StructLayout(LayoutKind.Sequential)]
        public struct LASTINPUTINFO { public int Size; public int Time; }

        public delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);
        public delegate void WinEventProc(IntPtr hook, uint eventType, IntPtr window, int objectId, int childId, uint thread, uint time);
        private delegate bool MonitorEnumProc(IntPtr monitor, IntPtr dc, ref RECT rect, IntPtr data);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern IntPtr SetWindowsHookEx(int id, HookProc proc, IntPtr module, uint thread);
        [DllImport("user32.dll")]
        public static extern bool UnhookWindowsHookEx(IntPtr hook);
        [DllImport("user32.dll")]
        public static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")]
        public static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr module, WinEventProc proc, uint process, uint thread, uint flags);
        [DllImport("user32.dll")]
        public static extern bool UnhookWinEvent(IntPtr hook);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        public static extern IntPtr GetModuleHandle(string name);
        [DllImport("user32.dll")]
        public static extern bool GetCursorPos(out POINT point);
        [DllImport("user32.dll")]
        public static extern short GetAsyncKeyState(int vk);
        [DllImport("user32.dll")]
        public static extern IntPtr SetCursor(IntPtr cursor);
        [DllImport("user32.dll")]
        public static extern bool GetLastInputInfo(ref LASTINPUTINFO info);
        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint SendInput(uint count, INPUT[] inputs, int size);
        [DllImport("user32.dll")]
        private static extern bool EnumDisplayMonitors(IntPtr dc, IntPtr clip, MonitorEnumProc proc, IntPtr data);
        [DllImport("user32.dll")]
        private static extern int GetSystemMetrics(int index);
        [DllImport("user32.dll")]
        public static extern bool DestroyIcon(IntPtr icon);

        /// <summary>Asks Windows rather than trusting the hook, which misses releases over elevated windows.</summary>
        public static bool AnyMouseButtonDown()
        {
            foreach (int vk in new[] { 1, 2, 4, 5, 6 }) if (GetAsyncKeyState(vk) < 0) return true;
            return false;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct CURSORINFO { public int Size; public int Flags; public IntPtr Cursor; public POINT Point; }

        [DllImport("user32.dll")]
        public static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")]
        public static extern IntPtr WindowFromPoint(POINT point);
        [DllImport("user32.dll")]
        public static extern int GetWindowThreadProcessId(IntPtr window, out int process);
        [DllImport("user32.dll")]
        private static extern bool GetCursorInfo(ref CURSORINFO info);
        [DllImport("kernel32.dll")]
        private static extern IntPtr OpenProcess(uint access, bool inherit, int process);
        [DllImport("kernel32.dll")]
        public static extern bool CloseHandle(IntPtr handle);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern bool QueryFullProcessImageName(IntPtr process, int flags, System.Text.StringBuilder path, ref int length);

        /// <summary>Full path of a running program, or null. Works for more privileged programs too.</summary>
        public static string GetProcessPath(int process)
        {
            const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
            IntPtr handle = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, process);
            if (handle == IntPtr.Zero) return null;
            try
            {
                int length = 1024;
                var path = new System.Text.StringBuilder(length);
                return QueryFullProcessImageName(handle, 0, path, ref length) ? path.ToString() : null;
            }
            finally { CloseHandle(handle); }
        }

        public static bool IsCursorHidden()
        {
            var info = new CURSORINFO { Size = Marshal.SizeOf(typeof(CURSORINFO)) };
            return GetCursorInfo(ref info) && ((info.Flags & 1) == 0 || info.Cursor == IntPtr.Zero);
        }

        public static void MoveCursorBy(int dx, int dy) { SendMouse(dx, dy, 0, MOUSEEVENTF_MOVE); }

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

        /// <summary>Windows versions without dark title bars just refuse the attribute.</summary>
        public static void UseDarkTitleBar(IntPtr window)
        {
            const int Current = 20, BeforeWindows10Version2004 = 19;
            int on = 1;
            if (DwmSetWindowAttribute(window, Current, ref on, sizeof(int)) != 0)
                DwmSetWindowAttribute(window, BeforeWindows10Version2004, ref on, sizeof(int));
        }

        /// <summary>All monitors in physical pixels, primary (the one at 0,0) first.</summary>
        public static ScreenLayout GetScreens()
        {
            var rects = new List<RectI>();
            EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr monitor, IntPtr dc, ref RECT r, IntPtr data) =>
            {
                var rect = new RectI(r.Left, r.Top, r.Right, r.Bottom);
                if (rect.Left == 0 && rect.Top == 0) rects.Insert(0, rect); else rects.Add(rect);
                return true;
            }, IntPtr.Zero);
            if (rects.Count == 0) rects.Add(new RectI(0, 0, 1920, 1080)); // no display attached right now
            return new ScreenLayout(rects);
        }

        public static void MoveCursor(ScreenLayout screens, PointI p)
        {
            RectI b = screens.Bounds;
            SendMouse(Normalize(p.X - b.Left, b.Width), Normalize(p.Y - b.Top, b.Height), 0,
                MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK);
        }

        /// <summary>Windows maps n back to floor(n * size / 65536), so round up to land on the exact pixel.</summary>
        private static int Normalize(int offset, int size)
        {
            return (int)(((long)offset * 65536 + size - 1) / size);
        }

        public static void SendButton(int button, bool down)
        {
            // The sender reports logical buttons; Windows swaps injected ones again for left-handed setups.
            if (button < 2 && GetSystemMetrics(SM_SWAPBUTTON) != 0) button = 1 - button;
            switch (button)
            {
                case 0: SendMouse(0, 0, 0, down ? MOUSEEVENTF_LEFTDOWN : MOUSEEVENTF_LEFTUP); break;
                case 1: SendMouse(0, 0, 0, down ? MOUSEEVENTF_RIGHTDOWN : MOUSEEVENTF_RIGHTUP); break;
                case 2: SendMouse(0, 0, 0, down ? MOUSEEVENTF_MIDDLEDOWN : MOUSEEVENTF_MIDDLEUP); break;
                case 3:
                case 4: SendMouse(0, 0, button - 2, down ? MOUSEEVENTF_XDOWN : MOUSEEVENTF_XUP); break;
            }
        }

        public static void SendWheel(int delta, bool horizontal)
        {
            SendMouse(0, 0, delta, horizontal ? MOUSEEVENTF_HWHEEL : MOUSEEVENTF_WHEEL);
        }

        /// <summary>Windows ignores Win+L from a program, so the controlled PC has to ask for it this way.</summary>
        public static void LockPc()
        {
            if (!LockWorkStation()) Log.Write("Could not lock this PC, error " + Marshal.GetLastWin32Error());
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool LockWorkStation();

        /// <returns>False if Windows did not take it.</returns>
        public static bool SendKey(int vk, int scan, KeyFlags flags)
        {
            var k = new KEYBDINPUT { ExtraInfo = Signature };
            if ((flags & KeyFlags.Up) != 0) k.Flags |= KEYEVENTF_KEYUP;
            if (vk == VK_PACKET)
            {
                k.Scan = (ushort)scan;
                k.Flags |= KEYEVENTF_UNICODE;
            }
            else
            {
                k.Scan = (ushort)scan;
                if ((flags & KeyFlags.Extended) != 0 && vk != VK_RSHIFT) k.Flags |= KEYEVENTF_EXTENDEDKEY;
                // Scan codes keep the controlled PC's own keyboard layout in charge. Pause and Num Lock share
                // a scan code, and media keys often have none, so those go by virtual key.
                bool byVk = scan == 0 || vk == VK_PAUSE || vk == VK_NUMLOCK || (vk >= VK_BROWSER_BACK && vk <= VK_LAUNCH_APP2);
                if (byVk) k.Vk = (ushort)vk; else k.Flags |= KEYEVENTF_SCANCODE;
            }
            return Send(new INPUT { Type = 1, Data = new INPUTUNION { Keyboard = k } });
        }

        private static void SendMouse(int x, int y, int data, uint flags)
        {
            Send(new INPUT
            {
                Type = 0,
                Data = new INPUTUNION { Mouse = new MOUSEINPUT { X = x, Y = y, MouseData = data, Flags = flags, ExtraInfo = Signature } }
            });
        }

        /// <summary>0 if Windows took the last input, otherwise why not.</summary>
        public static volatile int SendError;

        private static bool Send(INPUT input)
        {
            bool sent = SendInput(1, new[] { input }, Marshal.SizeOf(typeof(INPUT))) == 1;
            SendError = sent ? 0 : Math.Max(1, Marshal.GetLastWin32Error());
            return sent;
        }
    }
}
