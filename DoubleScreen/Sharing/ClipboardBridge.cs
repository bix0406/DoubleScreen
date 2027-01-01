using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;


namespace DoubleScreen.Sharing
{
    /// <summary>
    /// Connects the Windows clipboard to the other PC. Lives on a thread of its own, because while Explorer pastes, each of
    /// its reads waits here for the network.
    /// </summary>
    public sealed class ClipboardBridge : IDisposable
    {
        private readonly ClipEndpoint _endpoint = new ClipEndpoint();
        private readonly Thread _thread;
        private readonly ManualResetEvent _ready = new ManualResetEvent(false);
        private Listener _window;
        private RemoteFilesObject _current;
        private string _lastRemoteText;

        /// <summary>A paste from the other PC began. Raised on a background thread.</summary>
        public event Action<Transfer> TransferStarted;

        public ClipboardBridge()
        {
            _endpoint.TextArrived += text => Post(() => PutText(text));
            _endpoint.FilesOffered += files => Post(() => PutFiles(files));
            _endpoint.Withdrawn += () => Post(ClearOurs);
            _endpoint.MovedAway += () => Post(ClearMovedFiles);
            _thread = new Thread(Run) { IsBackground = true, Name = "Clipboard" };
            _thread.SetApartmentState(ApartmentState.STA);
            _thread.Start();
            _ready.WaitOne();
        }

        public void Attach(Action<DoubleScreen.Core.Message> send, string peerName) { _endpoint.Attach(send, peerName); }
        public void Detach(string reason) { _endpoint.Detach(reason); }
        public void Handle(DoubleScreen.Core.Message m) { _endpoint.Handle(m); }

        private void Run()
        {
            Application.OleRequired();
            _window = new Listener(ReadLocal);
            _ready.Set();
            Application.Run();
            ClearOurs(); // what we put there only works while we run
            _window.Dispose();
        }

        private void Post(Action action)
        {
            try { _window.BeginInvoke(action); }
            catch (InvalidOperationException) { } // shutting down
        }

        // ---- Copied here ------------------------------------------------------------------------------------

        private void ReadLocal()
        {
            try
            {
                if (IsClipboardFormatAvailable(Id(RemoteFilesObject.MarkerFormat))) return; // it came from the other PC
                System.Windows.Forms.IDataObject data = null;
                Retry(() => data = Clipboard.GetDataObject());
                if (data != null && IsPrivate(data)) { _endpoint.OfferNothing(); return; }
                string[] paths = data != null && data.GetDataPresent(DataFormats.FileDrop) ? data.GetData(DataFormats.FileDrop) as string[] : null;
                if (paths != null && paths.Length > 0)
                {
                    _endpoint.OfferFiles(paths, IsCut(data));
                    return;
                }
                string text = data != null && data.GetDataPresent(DataFormats.UnicodeText) ? data.GetData(DataFormats.UnicodeText) as string : null;
                // Some clipboard tools put the same text back without our mark. Sending it on would go around in circles.
                string last = _lastRemoteText;
                _lastRemoteText = null;
                if (!string.IsNullOrEmpty(text) && text == last) return;
                if (string.IsNullOrEmpty(text)) _endpoint.OfferNothing(); else _endpoint.OfferText(text);
            }
            catch (ExternalException ex) { Log.Write("Could not read the clipboard: " + ex.Message); }
        }

        private static bool IsCut(System.Windows.Forms.IDataObject data)
        {
            var effect = data.GetData("Preferred DropEffect") as MemoryStream;
            return effect != null && effect.Length >= 4 && (effect.ReadByte() & 3) == 2; // move, and not also copy
        }

        /// <summary>Password managers mark what they copy: two formats by being there, the others by holding zero.</summary>
        private static bool IsPrivate(System.Windows.Forms.IDataObject data)
        {
            if (data.GetDataPresent("ExcludeClipboardContentFromMonitorProcessing") || data.GetDataPresent("Clipboard Viewer Ignore")) return true;
            foreach (string format in new[] { "CanIncludeInClipboardHistory", "CanUploadToCloudClipboard" })
            {
                var value = data.GetData(format) as MemoryStream;
                if (value != null && value.Length > 0 && value.ReadByte() == 0) return true;
            }
            return false;
        }

        /// <summary>The files that were cut here are on the other PC now, so the clipboard must not offer them any more.</summary>
        private void ClearMovedFiles()
        {
            try
            {
                if (!Clipboard.ContainsFileDropList()) return;
                foreach (string path in Clipboard.GetFileDropList()) if (File.Exists(path) || Directory.Exists(path)) return;
                Clipboard.Clear();
            }
            catch (ExternalException) { }
        }

        // ---- Copied on the other PC -------------------------------------------------------------------------

        private void PutText(string text)
        {
            var data = new DataObject();
            data.SetData(DataFormats.UnicodeText, text);
            data.SetData(RemoteFilesObject.MarkerFormat, new MemoryStream(new byte[] { 1 }));
            try
            {
                Retry(() => Clipboard.SetDataObject(data, true));
                _current = null;
                _lastRemoteText = text;
            }
            catch (ExternalException ex) { Log.Write("Could not write the clipboard: " + ex.Message); }
        }

        private void PutFiles(RemoteFiles files)
        {
            RemoteFilesObject data = null;
            data = new RemoteFilesObject(files, t => { var h = TransferStarted; if (h != null) h(t); },
                () => Post(() => { if (_current == data) ClearOurs(); }));
            try
            {
                Retry(() => Marshal.ThrowExceptionForHR(OleSetClipboard(data)));
                _current = data;
                _lastRemoteText = null;
            }
            catch (ExternalException ex) { Log.Write("Could not write the clipboard: " + ex.Message); }
        }

        /// <summary>Takes back files that can no longer be fetched. Text stays, as it is complete.</summary>
        private void ClearOurs()
        {
            if (_current == null) return;
            if (OleIsCurrentClipboard(_current) == 0) OleSetClipboard(null);
            _current = null;
        }

        /// <summary>Only one program at a time can have the clipboard open, so being refused is normal.</summary>
        private static void Retry(Action action)
        {
            for (int i = 0; ; i++)
            {
                try { action(); return; }
                catch (ExternalException) { if (i == 10) throw; }
                Thread.Sleep(50);
            }
        }

        public void Dispose()
        {
            _endpoint.Dispose();
            Post(Application.ExitThread);
            _thread.Join(3000);
        }

        private static uint Id(string format) { return RegisterClipboardFormat(format); }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern uint RegisterClipboardFormat(string name);
        [DllImport("user32.dll")]
        private static extern bool IsClipboardFormatAvailable(uint format);
        [DllImport("ole32.dll")]
        private static extern int OleSetClipboard([MarshalAs(UnmanagedType.Interface)] System.Runtime.InteropServices.ComTypes.IDataObject data);
        [DllImport("ole32.dll")]
        private static extern int OleIsCurrentClipboard([MarshalAs(UnmanagedType.Interface)] System.Runtime.InteropServices.ComTypes.IDataObject data);

        /// <summary>Invisible window that Windows tells about clipboard changes.</summary>
        private sealed class Listener : Control
        {
            private const int WM_CLIPBOARDUPDATE = 0x31D;
            private readonly System.Windows.Forms.Timer _settle = new System.Windows.Forms.Timer { Interval = 100 };

            public Listener(Action changed)
            {
                _settle.Tick += (s, e) => { _settle.Stop(); changed(); }; // programs often write in several steps
                CreateHandle();
                AddClipboardFormatListener(Handle);
            }

            protected override CreateParams CreateParams
            {
                get { CreateParams p = base.CreateParams; p.Parent = new IntPtr(-3); return p; } // HWND_MESSAGE
            }

            protected override void WndProc(ref System.Windows.Forms.Message m)
            {
                if (m.Msg == WM_CLIPBOARDUPDATE) { _settle.Stop(); _settle.Start(); }
                base.WndProc(ref m);
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing) { RemoveClipboardFormatListener(Handle); _settle.Dispose(); }
                base.Dispose(disposing);
            }

            [DllImport("user32.dll")]
            private static extern bool AddClipboardFormatListener(IntPtr window);
            [DllImport("user32.dll")]
            private static extern bool RemoveClipboardFormatListener(IntPtr window);
        }
    }
}
