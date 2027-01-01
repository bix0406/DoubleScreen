using System;
using System.IO;

namespace DoubleScreen
{
    /// <summary>Connection history for troubleshooting. Never log what is typed.</summary>
    internal static class Log
    {
        private const long MaxBytes = 512 * 1024;
        private static readonly object Gate = new object();
        public static string FilePath { get; set; }

        public static void Write(string text)
        {
            if (FilePath == null) return;
            lock (Gate)
            {
                try
                {
                    var info = new FileInfo(FilePath);
                    if (info.Exists && info.Length > MaxBytes) info.Delete();
                    File.AppendAllText(FilePath, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff  ") + text + Environment.NewLine);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }
}
