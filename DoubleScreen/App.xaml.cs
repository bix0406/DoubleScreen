using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Windows;
using DoubleScreen.Helper;
using Microsoft.Win32;

namespace DoubleScreen
{
    /// <summary>
    /// Lives in the tray. Options: --tray starts without the window, --config FILE uses another settings file
    /// (each settings file is its own instance), --restart waits for the previous instance to finish.
    /// </summary>
    public partial class App : Application
    {
        private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string RunValue = "DoubleScreen";

        private Mutex _instance;
        private bool _ownsInstance;
        private EventWaitHandle _showRequest;
        private MainWindow _window;
        private TrayIcon _tray;
        private TransferWindow _transfers;
        private string _customConfig;
        private string _settingsPath;

        public Engine Engine { get; private set; }
        public AppSettings Settings { get; private set; }

        public static bool IsElevated
        {
            get { using (var id = WindowsIdentity.GetCurrent()) return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator); }
        }

        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);
            bool tray = false, restart = false;
            for (int i = 0; i < e.Args.Length; i++)
            {
                if (e.Args[i] == "--tray") tray = true;
                else if (e.Args[i] == "--restart") restart = true;
                else if (e.Args[i] == "--config" && i + 1 < e.Args.Length) _customConfig = Path.GetFullPath(e.Args[++i]);
            }
            _settingsPath = _customConfig ??
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DoubleScreen", "settings.xml");

            if (!ClaimInstance(restart ? 10000 : 0))
            {
                Shutdown();
                return;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(_settingsPath));
            Log.FilePath = Path.ChangeExtension(_settingsPath, ".log");
            AppDomain.CurrentDomain.UnhandledException += (s, a) => Log.Write("Crash: " + a.ExceptionObject);

            Settings = AppSettings.Load(_settingsPath);
            Engine = new Engine();
            _tray = new TrayIcon(this);
            Engine.StatusChanged += s => Dispatcher.BeginInvoke(new Action(() =>
            {
                _tray.Update(s);
                if (_window != null) _window.UpdateStatus(s);
            }));

            Engine.Notice += text => Dispatcher.BeginInvoke(new Action(() => _tray.Notify(text)));
            Engine.TransferStarted += t => Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_transfers == null)
                {
                    _transfers = new TransferWindow();
                    _transfers.Closed += (s, a) => _transfers = null;
                }
                _transfers.Add(t);
            }));

            bool ready = Settings.Problem() == null;
            if (ready) Engine.Start(Settings);
            _tray.Update(Engine.Status);
            if (!tray || !ready) ShowSettings();
            if (ready) OfferHelper();
        }

        /// <summary>One instance per settings file. A second launch just brings up the window of the first.</summary>
        private bool ClaimInstance(int waitMs)
        {
            uint hash = 2166136261; // FNV-1a: stable, unlike string.GetHashCode
            foreach (byte b in Encoding.UTF8.GetBytes(_settingsPath.ToLowerInvariant())) hash = unchecked((hash ^ b) * 16777619);
            string name = @"Local\DoubleScreen-" + hash.ToString("x8");
            try
            {
                _showRequest = new EventWaitHandle(false, EventResetMode.AutoReset, name + "-show");
                _instance = new Mutex(false, name);
                try { _ownsInstance = _instance.WaitOne(waitMs); }
                catch (AbandonedMutexException) { _ownsInstance = true; }
            }
            catch (UnauthorizedAccessException)
            {
                MessageBox.Show("DoubleScreen is already running as administrator. Look for its icon in the tray.", "DoubleScreen");
                return false;
            }
            if (!_ownsInstance)
            {
                _showRequest.Set();
                return false;
            }
            ThreadPool.RegisterWaitForSingleObject(_showRequest,
                (s, t) => Dispatcher.BeginInvoke(new Action(ShowSettings)), null, Timeout.Infinite, false);
            return true;
        }

        public void ShowSettings()
        {
            if (_window == null)
            {
                _window = new MainWindow(this);
                _window.Closed += (s, e) => _window = null;
            }
            _window.Show();
            if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
            _window.Activate();
        }

        public void Apply(AppSettings settings)
        {
            settings.Save(_settingsPath);
            Settings = settings;
            Engine.Start(settings);
            OfferHelper();
        }

        /// <summary>Asks once. An outdated helper is always mentioned, as nothing that needs it works until it is updated.</summary>
        private void OfferHelper()
        {
            bool outdated = HelperInstaller.IsOutdated;
            if (_customConfig != null || (HelperInstaller.IsInstalled && !outdated) || (Settings.HelperDeclined && !outdated)) return;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                ShowSettings(); // the question needs a window to belong to
                string why = Settings.Role == Core.Role.Controller ? "so that Win+L locks only the PC you are using"
                    : "so that this PC can be controlled while it is locked, and VMware too";
                string text = outdated ? "The DoubleScreen helper on this PC is from an earlier version. It has to be updated, " + why + ".\n\nUpdate it now?"
                    : "DoubleScreen needs its helper on this PC, " + why + ".\n\nInstall it now?";
                if (MessageBox.Show(_window, text + " Windows will ask for permission.", "DoubleScreen", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
                {
                    if (_window != null) _window.ChangeHelper(true);
                }
                else if (!outdated)
                {
                    Settings.HelperDeclined = true;
                    Settings.Save(_settingsPath);
                }
            }));
        }

        public bool StartsWithWindows
        {
            get { using (var k = Registry.CurrentUser.OpenSubKey(RunKey)) return k != null && k.GetValue(RunValue) != null; }
            set
            {
                using (var k = Registry.CurrentUser.CreateSubKey(RunKey))
                {
                    if (value) k.SetValue(RunValue, "\"" + Assembly.GetExecutingAssembly().Location + "\" --tray" + ConfigArgument());
                    else k.DeleteValue(RunValue, false);
                }
            }
        }

        private string ConfigArgument()
        {
            return _customConfig == null ? "" : " --config \"" + _customConfig + "\"";
        }

        public void RestartAsAdministrator()
        {
            try
            {
                Process.Start(new ProcessStartInfo(Assembly.GetExecutingAssembly().Location, "--tray --restart" + ConfigArgument())
                {
                    UseShellExecute = true,
                    Verb = "runas"
                });
            }
            catch (Win32Exception) { return; } // the user declined the prompt
            Quit();
        }

        public void Quit()
        {
            Shutdown();
        }

        protected override void OnExit(ExitEventArgs e)
        {
            if (_tray != null) _tray.Dispose();
            if (Engine != null) Engine.Dispose();
            if (_ownsInstance) _instance.ReleaseMutex();
            base.OnExit(e);
        }
    }
}
