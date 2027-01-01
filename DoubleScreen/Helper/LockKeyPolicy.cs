using System;
using Microsoft.Win32;

namespace DoubleScreen.Helper
{
    /// <summary>
    /// Windows acts on Win+L before any program can, so the only way to keep it from locking this PC is the Windows policy against
    /// locking. The helper sets it just while the Win key is held for the other PC. What was there before is noted next to it, so that
    /// it is put back even after a crash or a power cut.
    /// </summary>
    internal static class LockKeyPolicy
    {
        public const string Value = "DisableLockWorkstation";
        private const string Note = "DoubleScreenLockKey", Nothing = "none";
        private static readonly object Gate = new object();

        public static void Set(string user, bool hold)
        {
            string path = user + @"\Software\Microsoft\Windows\CurrentVersion\Policies\System";
            lock (Gate)
            using (RegistryKey key = hold ? Registry.Users.CreateSubKey(path) : Registry.Users.OpenSubKey(path, true))
                if (key != null) Set(key, hold); // null when the user has signed out or has no policies
        }

        internal static void Set(RegistryKey key, bool hold)
        {
            string note = key.GetValue(Note) as string;
            object now = key.GetValue(Value);
            if (hold)
            {
                if (note != null || (now is int && (int)now != 0)) return; // done already, or an administrator's own rule
                key.SetValue(Note, now == null ? Nothing : "0");
                key.SetValue(Value, 1, RegistryValueKind.DWord);
            }
            else if (note != null)
            {
                if (note == Nothing) key.DeleteValue(Value, false); else key.SetValue(Value, 0, RegistryValueKind.DWord);
                key.DeleteValue(Note, false);
            }
        }
    }
}
