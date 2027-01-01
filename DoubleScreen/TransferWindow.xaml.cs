using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;
using System.Windows.Threading;
using DoubleScreen.Input;
using DoubleScreen.Sharing;

namespace DoubleScreen
{
    /// <summary>
    /// Shows files arriving from the other PC. Appears beside the tray without taking the focus, and goes away by itself
    /// unless there is something to read. Closing it stops what is still running.
    /// </summary>
    public partial class TransferWindow : Window
    {
        private const int ShowDoneMs = 3000;
        private readonly ObservableCollection<TransferView> _views = new ObservableCollection<TransferView>();
        private readonly DispatcherTimer _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };

        public TransferWindow()
        {
            InitializeComponent();
            List.ItemsSource = _views;
            SourceInitialized += (o, e) => Native.UseDarkTitleBar(new WindowInteropHelper(this).Handle);
            SizeChanged += (o, e) => Place(e.PreviousSize);
            _timer.Tick += (o, e) => Refresh();
            Closed += (o, e) =>
            {
                _timer.Stop();
                foreach (TransferView v in _views) v.Transfer.Cancel(); // does nothing to finished ones
            };
        }

        public void Add(Transfer transfer)
        {
            _views.Add(new TransferView(transfer));
            Refresh();
            _timer.Start();
            Show();
        }

        /// <summary>Bottom right, growing upwards, unless the user moved it.</summary>
        private void Place(Size before)
        {
            Rect area = SystemParameters.WorkArea;
            if (before.Height == 0)
            {
                Left = area.Right - ActualWidth - 12;
                Top = area.Bottom - ActualHeight - 12;
            }
            else Top = Math.Max(area.Top, Top + before.Height - ActualHeight);
        }

        private void Refresh()
        {
            foreach (TransferView v in _views.ToArray())
            {
                v.Update();
                if (v.FinishedFor > ShowDoneMs && !v.NeedsReading && !IsMouseOver) _views.Remove(v);
            }
            if (_views.Count == 0) { Close(); return; }

            TransferView running = _views.FirstOrDefault(v => !v.Transfer.IsOver);
            Taskbar.ProgressState = running != null ? TaskbarItemProgressState.Normal
                : _views.Any(v => v.Transfer.State == TransferState.Failed) ? TaskbarItemProgressState.Error : TaskbarItemProgressState.None;
            Taskbar.ProgressValue = running != null ? running.Fraction : 1;
            Title = running != null && running.Transfer.Files != null ? (int)(running.Fraction * 100) + "% - DoubleScreen" : "DoubleScreen";
        }

        private void OnButton(object sender, RoutedEventArgs e)
        {
            var view = (TransferView)((FrameworkElement)sender).DataContext;
            if (view.Transfer.IsOver) _views.Remove(view);
            else view.Transfer.Cancel();
            Refresh();
        }
    }

    /// <summary>The texts and numbers for one transfer.</summary>
    public sealed class TransferView : INotifyPropertyChanged
    {
        private const int PaceMs = 5000, StalledMs = 3000;
        private struct Sample { public int Tick; public long Bytes; }
        private readonly Queue<Sample> _samples = new Queue<Sample>();
        private int _overSince;

        public readonly Transfer Transfer;
        public event PropertyChangedEventHandler PropertyChanged;

        public TransferView(Transfer transfer) { Transfer = transfer; }

        public string Title { get; private set; }
        public string Detail { get; private set; }
        public string Amount { get; private set; }
        public string Pace { get; private set; }
        public double Fraction { get; private set; }
        public Visibility BarVisibility { get { return Transfer.IsOver ? Visibility.Collapsed : Visibility.Visible; } }
        public Visibility ButtonVisibility { get { return Transfer.State == TransferState.Finishing ? Visibility.Hidden : Visibility.Visible; } }
        public string ButtonText { get { return Transfer.IsOver ? "Close" : "Cancel"; } }
        public TextWrapping DetailWrapping { get { return Transfer.IsOver ? TextWrapping.Wrap : TextWrapping.NoWrap; } }
        public Brush DetailBrush
        {
            get { return (Brush)Application.Current.FindResource(Transfer.State == TransferState.Failed ? "Error" : "Muted"); }
        }

        public bool NeedsReading { get { return Transfer.Message != null && Transfer.State != TransferState.Cancelled; } }
        public int FinishedFor { get { return Transfer.IsOver ? unchecked(Environment.TickCount - _overSince) : 0; } }

        public void Update()
        {
            Transfer t = Transfer;
            if (!t.IsOver) _overSince = Environment.TickCount;
            TransferState state = t.State;
            long done = Math.Min(t.BytesDone, t.TotalBytes);
            string verb = t.Cut ? "Moving" : "Copying", past = t.Cut ? "Moved" : "Copied";
            Fraction = t.TotalBytes > 0 ? (double)done / t.TotalBytes : 0;
            Amount = Math.Min(t.FilesDone, t.FileCount) + " of " + Files(t.FileCount) + ", " + Size(done) + " of " + Size(t.TotalBytes);
            Pace = "";
            switch (state)
            {
                case TransferState.Preparing:
                    Title = verb + " from " + t.PeerName;
                    Detail = "Reading the list of files\u2026";
                    Amount = "";
                    break;
                case TransferState.Running:
                    Title = verb + " from " + t.PeerName;
                    Detail = t.CurrentName;
                    Pace = t.IdleMs > StalledMs ? "Waiting for Windows or the other PC" : Estimate(done, t.TotalBytes);
                    break;
                case TransferState.Finishing:
                    Title = "Finishing";
                    Detail = t.Cut ? "Deleting the originals on " + t.PeerName : "Windows is saving the files";
                    break;
                case TransferState.Done:
                    Title = past + " " + Files(t.FileCount) + " from " + t.PeerName;
                    if (t.Cut && t.Message != null) Title = "Copied files from " + t.PeerName;
                    Detail = t.Message ?? "";
                    Amount = Size(t.TotalBytes);
                    break;
                case TransferState.Cancelled:
                    Title = "Cancelled";
                    Detail = t.Cut ? "The originals are still on " + t.PeerName + "." : "";
                    break;
                case TransferState.Failed:
                    Title = "Could not " + (t.Cut ? "move" : "copy") + " everything from " + t.PeerName;
                    Detail = t.Message + (t.Cut ? " The originals are still there." : "");
                    if (t.Files == null) Amount = "";
                    break;
            }
            var h = PropertyChanged;
            if (h != null) h(this, new PropertyChangedEventArgs(null)); // all of them
        }

        private string Estimate(long done, long total)
        {
            int now = Environment.TickCount;
            _samples.Enqueue(new Sample { Tick = now, Bytes = done });
            while (_samples.Count > 2 && unchecked(now - _samples.Peek().Tick) > PaceMs) _samples.Dequeue();
            Sample first = _samples.Peek();
            int ms = unchecked(now - first.Tick);
            if (ms < 800 || done <= first.Bytes) return "";
            double perSecond = (done - first.Bytes) * 1000.0 / ms;
            return Size((long)perSecond) + "/s, " + Duration((total - done) / perSecond) + " left";
        }

        private static string Duration(double seconds)
        {
            if (seconds < 60) return Count((int)Math.Max(1, seconds), "second");
            if (seconds < 3600) return "about " + Count((int)Math.Round(seconds / 60), "minute");
            if (seconds < 360000) return "about " + Count((int)Math.Round(seconds / 3600), "hour");
            return "several days";
        }

        private static string Files(int n) { return Count(n, "file"); }
        private static string Count(int n, string what) { return n.ToString("N0") + " " + what + (n == 1 ? "" : "s"); }

        private static string Size(long bytes)
        {
            string[] units = { "bytes", "KB", "MB", "GB", "TB" };
            double v = bytes;
            int u = 0;
            while (v >= 1000 && u < units.Length - 1) { v /= 1024; u++; }
            return v.ToString(u == 0 || v >= 100 ? "N0" : "N1") + " " + units[u];
        }
    }
}
