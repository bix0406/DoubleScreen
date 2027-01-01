using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.ServiceProcess;
using System.Threading;
using System.Windows;
using Microsoft.Win32;

namespace DoubleScreen.Helper
{
    /// <summary>
    /// Installs and removes the helper for the password screen and VMware. The service runs a copy in Program Files, because a System service must
    /// not run a file that normal programs can replace.
    /// </summary>
    internal static class HelperInstaller
    {
        /// <summary>Raise this when the app needs something from the helper that an installed one cannot do yet.</summary>
        public const string Version = "3";
        public const string ServiceName = "DoubleScreenVMwareHelper"; // from when it was only for VMware; changing it would leave the old one behind
        private const string ServiceKey = @"SYSTEM\CurrentControlSet\Services\" + ServiceName;

        public static string InstalledProgram { get { return Path.Combine(Folder, "DoubleScreen.exe"); } }
        public static string LogFile { get { return Path.Combine(Folder, "helper.log"); } }

        private static string Folder
        {
            get
            {
                // From the registry: environment variables can be changed by the user.
                using (var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, Environment.Is64BitOperatingSystem ? RegistryView.Registry64 : RegistryView.Registry32))
                using (var key = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion"))
                    return Path.Combine((string)key.GetValue("ProgramFilesDir"), "DoubleScreen");
            }
        }

        public static bool IsInstalled
        {
            get { using (var k = Registry.LocalMachine.OpenSubKey(ServiceKey)) return k != null; }
        }

        /// <summary>The installed helper is from an earlier version of the app and cannot work with this one.</summary>
        public static bool IsOutdated
        {
            get
            {
                using (var k = Registry.LocalMachine.OpenSubKey(ServiceKey))
                    return k != null && !(k.GetValue("ImagePath") as string ?? "").EndsWith(" --service " + Version);
            }
        }

        public static bool IsRunning
        {
            get
            {
                try { using (var s = new ServiceController(ServiceName)) return s.Status == ServiceControllerStatus.Running; }
                catch (InvalidOperationException) { return false; }
            }
        }

        /// <summary>Starts this program again with administrator rights to install or remove. False if it failed or was declined.</summary>
        public static bool RunElevated(bool install)
        {
            try
            {
                using (Process p = Process.Start(new ProcessStartInfo(Assembly.GetExecutingAssembly().Location, install ? "--install-helper" : "--remove-helper")
                {
                    UseShellExecute = true,
                    Verb = "runas"
                }))
                {
                    p.WaitForExit();
                    return p.ExitCode == 0;
                }
            }
            catch (Win32Exception) { return false; } // the user declined the prompt
        }

        /// <summary>Runs in the elevated process.</summary>
        public static int Execute(bool install)
        {
            try
            {
                if (install) Install(); else Remove();
                return 0;
            }
            catch (Exception ex)
            {
                MessageBox.Show("Could not " + (install ? "install" : "remove") + " the helper.\n\n" + ex.Message, "DoubleScreen",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return 1;
            }
        }

        private static void Install()
        {
            string source = Assembly.GetExecutingAssembly().Location, target = InstalledProgram;
            StopService();
            Directory.CreateDirectory(Folder);
            if (!string.Equals(source, target, StringComparison.OrdinalIgnoreCase)) Retry(() => File.Copy(source, target, true));

            string path = "binPath= \"\\\"" + target + "\\\" --service " + Version + "\"";
            if (IsInstalled) ServiceControl("config " + ServiceName + " " + path + " start= auto DisplayName= \"DoubleScreen helper\"");
            else ServiceControl("create " + ServiceName + " " + path + " start= auto obj= LocalSystem DisplayName= \"DoubleScreen helper\"");
            ServiceControl("description " + ServiceName + " \"Lets DoubleScreen control the password screen and VMware virtual machines from the other PC.\"");
            ServiceControl("failure " + ServiceName + " reset= 3600 actions= restart/5000/restart/5000/restart/60000");
            using (var s = new ServiceController(ServiceName))
            {
                s.Start();
                s.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(20));
            }
        }

        private static void Remove()
        {
            StopService();
            if (IsInstalled) ServiceControl("delete " + ServiceName);
            bool runningFromThere = string.Equals(Assembly.GetExecutingAssembly().Location, InstalledProgram, StringComparison.OrdinalIgnoreCase);
            if (!runningFromThere && File.Exists(InstalledProgram)) Retry(() => File.Delete(InstalledProgram));
            File.Delete(LogFile);
            try { Directory.Delete(Folder); } // only when empty
            catch (IOException) { }
        }

        private static void StopService()
        {
            if (!IsInstalled) return;
            using (var s = new ServiceController(ServiceName))
            {
                if (s.Status == ServiceControllerStatus.Stopped) return;
                s.Stop();
                s.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(20));
            }
        }

        /// <summary>The stopped service's program file stays locked for a moment.</summary>
        private static void Retry(Action action)
        {
            for (int i = 0; ; i++)
            {
                try { action(); return; }
                catch (Exception ex)
                {
                    if (i == 20 || !(ex is IOException || ex is UnauthorizedAccessException)) throw;
                    Thread.Sleep(250);
                }
            }
        }

        private static void ServiceControl(string arguments)
        {
            using (Process p = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "sc.exe"), arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true
            }))
            {
                string output = p.StandardOutput.ReadToEnd();
                p.WaitForExit();
                if (p.ExitCode != 0) throw new InvalidOperationException(output.Trim());
            }
        }
    }
}
