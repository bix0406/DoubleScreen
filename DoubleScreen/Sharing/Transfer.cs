using System;
using System.Threading;

namespace DoubleScreen.Sharing
{
    public enum TransferState { Preparing, Running, Finishing, Done, Failed, Cancelled }

    /// <summary>One paste from the other PC, as shown in the progress dialog. Written by the transfer, polled by the dialog.</summary>
    public sealed class Transfer
    {
        private readonly ManualResetEvent _cancel = new ManualResetEvent(false);
        private readonly object _gate = new object();
        private long _bytes;
        private int _lastActivity = Environment.TickCount;

        public readonly string PeerName;
        public readonly bool Cut;
        private volatile FileManifest _files;
        private volatile string _currentName;
        private volatile string _message;
        private volatile int _filesDone;

        public int FileCount { get; private set; }
        public long TotalBytes { get; private set; }
        public TransferState State { get; private set; }
        public FileManifest Files { get { return _files; } }
        public string CurrentName { get { return _currentName; } }
        /// <summary>What went wrong, or a remark about a finished transfer.</summary>
        public string Message { get { return _message; } }
        public int FilesDone { get { return _filesDone; } }
        public long BytesDone { get { return Interlocked.Read(ref _bytes); } }
        public WaitHandle Cancelling { get { return _cancel; } }
        /// <summary>Time since data was last read, for example while Explorer asks whether to replace a file.</summary>
        public int IdleMs { get { return unchecked(Environment.TickCount - Volatile.Read(ref _lastActivity)); } }
        public bool IsOver { get { return State == TransferState.Done || State == TransferState.Failed || State == TransferState.Cancelled; } }

        internal Action OnCancel;

        public Transfer(string peerName, bool cut) { PeerName = peerName; Cut = cut; }

        internal void Begin(FileManifest files)
        {
            int count = 0;
            long total = 0;
            foreach (FileEntry e in files.Entries) if (!e.IsFolder) { count++; total += e.Size; }
            FileCount = count;
            TotalBytes = total;
            _files = files;
            Set(TransferState.Running, null);
        }

        internal void Progress(string name, int bytes)
        {
            _currentName = name;
            Interlocked.Add(ref _bytes, bytes);
            Volatile.Write(ref _lastActivity, Environment.TickCount);
        }

        internal void FileDone() { _filesDone++; }

        /// <summary>The first ending counts: an error that follows a cancellation is not news.</summary>
        internal void Set(TransferState state, string message)
        {
            lock (_gate)
            {
                if (IsOver) return;
                _message = message;
                State = state;
            }
            if (!IsOver) return;
            // Without the message, as that can contain a file name.
            Log.Write("Paste from " + PeerName + ": " + State + ", " + FilesDone + " of " + FileCount + " files, " + BytesDone + " bytes");
        }

        public void Cancel()
        {
            Set(TransferState.Cancelled, null);
            _cancel.Set();
            Action h = OnCancel;
            if (h != null) h();
        }
    }
}
