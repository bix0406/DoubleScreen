using System;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using DoubleScreen.Core;
using DoubleScreen.Helper;
using DoubleScreen.Input;

namespace DoubleScreen
{
    /// <summary>Settings window. Closing it leaves the app running in the tray.</summary>
    public partial class MainWindow : Window
    {
        private readonly App _app;
        private readonly DispatcherTimer _latencyTimer;
        private readonly bool _loaded;

        public MainWindow(App app)
        {
            _app = app;
            InitializeComponent();
            SourceInitialized += (o, e) => Native.UseDarkTitleBar(new WindowInteropHelper(this).Handle);
            MaxHeight = SystemParameters.WorkArea.Height;

            AppSettings s = app.Settings;
            (s.Role == Role.Controller ? ControllerRadio : ControlledRadio).IsChecked = true;
            (s.Listen ? ListenRadio : ConnectRadio).IsChecked = true;
            HostBox.Text = s.Host;
            PortBox.Text = s.Port.ToString(CultureInfo.InvariantCulture);
            CodeBox.Text = s.Code;
            switch (s.OtherScreen)
            {
                case Side.Left: LeftSpot.IsChecked = true; break;
                case Side.Top: TopSpot.IsChecked = true; break;
                case Side.Bottom: BottomSpot.IsChecked = true; break;
                default: RightSpot.IsChecked = true; break;
            }
            EdgeBox.IsChecked = s.EdgeSwitching;
            HotkeyBox.Text = s.SwitchHotkey;
            SpeedSlider.Value = s.PointerSpeed;
            SpeedText.Text = SpeedLabel();
            StartupBox.IsChecked = app.StartsWithWindows;
            ClipboardBox.IsChecked = s.ShareClipboard;
            AwakeBox.IsChecked = s.KeepAwake;
            _loaded = true;
            OnChoiceChanged(null, null);
            OnCodeChanged(null, null);

            UpdateStatus(app.Engine.Status);
            _latencyTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _latencyTimer.Tick += (o, e) => UpdateStatus(_app.Engine.Status);
            _latencyTimer.Start();
            Closed += (o, e) => _latencyTimer.Stop();
        }

        public void UpdateStatus(EngineStatus status)
        {
            System.Drawing.Color c = TrayIcon.StateColor(status.State);
            StatusDot.Fill = new SolidColorBrush(Color.FromRgb(c.R, c.G, c.B));
            int latency = _app.Engine.LatencyMs;
            bool live = status.State == LinkState.Connected || status.State == LinkState.InControl;
            StatusText.Text = live && latency >= 0 ? status.Text + " (" + latency + " ms)" : status.Text;
        }

        private void OnChoiceChanged(object sender, RoutedEventArgs e)
        {
            if (!_loaded) return;
            bool controller = ControllerRadio.IsChecked == true, listen = ListenRadio.IsChecked == true;
            ScreensPanel.Visibility = controller ? Visibility.Visible : Visibility.Collapsed;
            ControlledPanel.Visibility = controller ? Visibility.Collapsed : Visibility.Visible;
            HostPanel.Visibility = listen ? Visibility.Collapsed : Visibility.Visible;
            Grid.SetColumn(PortPanel, listen ? 0 : 1);
            ConnectionHint.Text = listen
                ? "Waits for the connecting app on this port. Allow access if Windows Firewall asks."
                : "Connects to the waiting app at this address and port.";
            UpdateHelper();
        }

        private void UpdateHelper()
        {
            bool running = HelperInstaller.IsRunning, installed = HelperInstaller.IsInstalled, outdated = HelperInstaller.IsOutdated;
            bool keyboard = ControllerRadio.IsChecked == true;
            HelperHeading.Text = keyboard ? "Win+L" : "Locked PC and VMware";
            if (keyboard) HelperHint.Text = outdated ? "The helper is from an earlier version. Until you update it, Win+L always locks this PC too."
                : running ? "The helper is running, so Win+L locks only the PC you are using."
                : installed ? "The helper is installed but not running."
                : "Windows always locks this PC on Win+L. Install the helper to lock only the PC you are using. Windows will ask for permission.";
            else HelperHint.Text = outdated ? "The helper is from an earlier version. Until you update it, this PC cannot be controlled while it is locked, nor its virtual machines."
                : running ? "The helper is running, so this PC can be controlled while it is locked, and so can its virtual machines."
                : installed ? "The helper is installed but not running."
                : "Windows blocks remote input to the password screen of a locked PC and to virtual machines. Install the helper to control them. Windows will ask for permission.";
            HelperButton.Content = outdated ? "Update helper" : running ? "Remove helper" : installed ? "Repair helper" : "Install helper";
            HelperButton.Tag = !running || outdated; // true: clicking installs
        }

        private void OnHelperClick(object sender, RoutedEventArgs e) { ChangeHelper((bool)HelperButton.Tag); }

        public async void ChangeHelper(bool install)
        {
            HelperButton.IsEnabled = false;
            ErrorText.Text = "";
            bool done = await Task.Run(() => HelperInstaller.RunElevated(install));
            HelperButton.IsEnabled = true;
            UpdateHelper();
            if (!done) ErrorText.Text = install ? "The helper was not installed." : "The helper was not removed.";
        }

        private void OnCodeChanged(object sender, TextChangedEventArgs e)
        {
            if (!_loaded) return;
            CopyButton.Content = "Copy";
            int length = SecureChannel.NormalizeCode(CodeBox.Text).Length;
            CodeHint.Text = length > 0 && length < SecureChannel.StrongCodeLength
                ? "Short codes are easier to guess, and the code protects everything you type. Create makes a strong one."
                : "Use the same code on both PCs: type your own or press Create. It encrypts everything sent between them.";
        }

        private void OnCreateCode(object sender, RoutedEventArgs e)
        {
            CodeBox.Text = SecureChannel.GenerateCode();
        }

        private void OnCopy(object sender, RoutedEventArgs e)
        {
            if (CodeBox.Text.Length == 0) return;
            try
            {
                Clipboard.SetDataObject(CodeBox.Text, true);
                CopyButton.Content = "Copied";
            }
            catch (ExternalException) { ErrorText.Text = "Another program is using the clipboard. Try again."; }
        }

        private void OnHotkeyKeyDown(object sender, KeyEventArgs e)
        {
            Key key = e.Key == Key.System ? e.SystemKey : e.Key;
            ModifierKeys mods = Keyboard.Modifiers;
            if (key == Key.Tab && (mods & ~ModifierKeys.Shift) == 0) return; // keep keyboard navigation working
            e.Handled = true;
            if (Hotkey.IsModifier(key)) return;
            var hotkey = new Hotkey
            {
                Key = key,
                Ctrl = (mods & ModifierKeys.Control) != 0,
                Alt = (mods & ModifierKeys.Alt) != 0,
                Shift = (mods & ModifierKeys.Shift) != 0,
                Win = Keyboard.IsKeyDown(Key.LWin) || Keyboard.IsKeyDown(Key.RWin)
            };
            if (hotkey.IsSafe)
            {
                HotkeyBox.Text = hotkey.ToString();
                ErrorText.Text = "";
            }
            else ErrorText.Text = "Include Ctrl, Alt or Win in the shortcut.";
        }

        private void OnSpeedChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_loaded) SpeedText.Text = SpeedLabel();
        }

        private string SpeedLabel() { return SpeedSlider.Value.ToString("0.0") + "\u00D7"; }

        private void OnStartupClick(object sender, RoutedEventArgs e)
        {
            _app.StartsWithWindows = StartupBox.IsChecked == true;
        }

        private void OnSave(object sender, RoutedEventArgs e)
        {
            int port;
            int.TryParse(PortBox.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out port);
            var s = new AppSettings
            {
                Role = ControllerRadio.IsChecked == true ? Role.Controller : Role.Controlled,
                Listen = ListenRadio.IsChecked == true,
                Host = HostBox.Text.Trim(),
                Port = port,
                OtherScreen = LeftSpot.IsChecked == true ? Side.Left : TopSpot.IsChecked == true ? Side.Top
                    : BottomSpot.IsChecked == true ? Side.Bottom : Side.Right,
                EdgeSwitching = EdgeBox.IsChecked == true,
                SwitchHotkey = HotkeyBox.Text,
                PointerSpeed = Math.Round(SpeedSlider.Value, 1),
                ShareClipboard = ClipboardBox.IsChecked == true,
                KeepAwake = AwakeBox.IsChecked == true,
                HelperDeclined = _app.Settings.HelperDeclined,
                Code = CodeBox.Text.Trim()
            };
            string problem = s.Problem();
            ErrorText.Text = problem ?? "";
            if (problem != null) return;
            try { _app.Apply(s); }
            catch (Exception ex)
            {
                Log.Write("Could not save settings: " + ex);
                ErrorText.Text = "Could not save the settings: " + ex.Message;
            }
        }
    }
}
