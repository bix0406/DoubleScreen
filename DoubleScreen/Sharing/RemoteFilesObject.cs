using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Threading;

namespace DoubleScreen.Sharing
{
    [ComImport, ComVisible(true), Guid("3D8B0590-F691-11D2-8EA9-006097DF5BD4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IDataObjectAsyncCapability
    {
        void SetAsyncMode([MarshalAs(UnmanagedType.Bool)] bool async);
        void GetAsyncMode([MarshalAs(UnmanagedType.Bool)] out bool async);
        void StartOperation(IBindCtx reserved);
        void InOperation([MarshalAs(UnmanagedType.Bool)] out bool busy);
        void EndOperation(int result, IBindCtx reserved, uint effects);
    }

    /// <summary>
    /// Puts files of the other PC on the clipboard without having them. Explorer asks for the list when it pastes, then reads
    /// each file as a stream, which fetches it over the network. Explorer itself creates the files, so its usual questions
    /// about replacing or permissions still appear.
    /// </summary>
    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    public sealed class RemoteFilesObject : System.Runtime.InteropServices.ComTypes.IDataObject, IDataObjectAsyncCapability
    {
        public const string MarkerFormat = "DoubleScreen.Remote";
        private const int ManifestFreshMs = 3000;
        private const int DescriptorSize = 592;
        private const int E_NOTIMPL = unchecked((int)0x80004001), DV_E_FORMATETC = unchecked((int)0x80040064), DV_E_LINDEX = unchecked((int)0x80040068),
            ERROR_CANCELLED = unchecked((int)0x800704C7);
        private const int CopyEffect = 1, MoveEffect = 2;

        private static readonly short Descriptor = Format("FileGroupDescriptorW"), Contents = Format("FileContents"),
            Preferred = Format("Preferred DropEffect"), Performed = Format("Performed DropEffect"), Marker = Format(MarkerFormat);

        private readonly RemoteFiles _remote;
        private readonly Action<Transfer> _started;
        private readonly Action _moved;
        private readonly object _gate = new object();
        private FileManifest _files;
        private int _filesFetched;
        private RemoteReader _reader;
        private Transfer _transfer;
        private bool[] _complete;
        private bool _async = true, _inOperation;

        /// <param name="started">Told about every paste, to show its progress.</param>
        /// <param name="moved">Told when a cut is finished and there is nothing left to paste.</param>
        public RemoteFilesObject(RemoteFiles remote, Action<Transfer> started, Action moved)
        {
            _remote = remote; _started = started; _moved = moved;
        }

        // ---- What Explorer asks for -------------------------------------------------------------------------

        public void GetData(ref FORMATETC format, out STGMEDIUM medium)
        {
            medium = new STGMEDIUM();
            int problem = QueryGetData(ref format);
            if (problem != 0) Marshal.ThrowExceptionForHR(problem);
            if (format.cfFormat == Contents)
            {
                int item = Math.Max(0, format.lindex);
                FileManifest files = _files ?? Files();
                if (item >= files.Entries.Count) Marshal.ThrowExceptionForHR(DV_E_LINDEX);
                medium.tymed = TYMED.TYMED_ISTREAM;
                medium.unionmember = Marshal.GetComInterfaceForObject(new ItemStream(this, files, item), typeof(IStream));
                return;
            }
            medium.tymed = TYMED.TYMED_HGLOBAL;
            if (format.cfFormat == Descriptor) medium.unionmember = Global(Describe(Files()));
            else medium.unionmember = Global(BitConverter.GetBytes(format.cfFormat == Preferred ? (_remote.Cut ? MoveEffect : CopyEffect) : 1));
        }

        public void GetDataHere(ref FORMATETC format, ref STGMEDIUM medium) { Marshal.ThrowExceptionForHR(E_NOTIMPL); }

        public int QueryGetData(ref FORMATETC format)
        {
            if (format.dwAspect != DVASPECT.DVASPECT_CONTENT) return DV_E_FORMATETC;
            if (format.cfFormat == Contents) return (format.tymed & TYMED.TYMED_ISTREAM) != 0 ? 0 : DV_E_FORMATETC;
            bool known = format.cfFormat == Descriptor || format.cfFormat == Preferred || format.cfFormat == Marker;
            return known && (format.tymed & TYMED.TYMED_HGLOBAL) != 0 ? 0 : DV_E_FORMATETC;
        }

        public IEnumFORMATETC EnumFormatEtc(DATADIR direction)
        {
            if (direction != DATADIR.DATADIR_GET) throw new NotImplementedException();
            var formats = new List<FORMATETC>();
            foreach (short f in new[] { Descriptor, Contents, Preferred, Marker })
                formats.Add(new FORMATETC
                {
                    cfFormat = f, dwAspect = DVASPECT.DVASPECT_CONTENT, lindex = -1, tymed = f == Contents ? TYMED.TYMED_ISTREAM : TYMED.TYMED_HGLOBAL
                });
            IEnumFORMATETC result;
            Marshal.ThrowExceptionForHR(SHCreateStdEnumFmtEtc((uint)formats.Count, formats.ToArray(), out result));
            return result;
        }

        /// <summary>Explorer reports back what it did with the files.</summary>
        public void SetData(ref FORMATETC format, ref STGMEDIUM medium, bool release)
        {
            if (format.cfFormat == Performed && medium.tymed == TYMED.TYMED_HGLOBAL)
            {
                IntPtr p = GlobalLock(medium.unionmember);
                int effect = p == IntPtr.Zero ? 0 : Marshal.ReadInt32(p);
                GlobalUnlock(medium.unionmember);
                if (!_inOperation) Ended(effect);
            }
            if (release) ReleaseStgMedium(ref medium);
        }

        public int GetCanonicalFormatEtc(ref FORMATETC input, out FORMATETC output) { output = input; return E_NOTIMPL; }
        public int DAdvise(ref FORMATETC format, ADVF flags, IAdviseSink sink, out int connection) { connection = 0; return E_NOTIMPL; }
        public void DUnadvise(int connection) { Marshal.ThrowExceptionForHR(E_NOTIMPL); }
        public int EnumDAdvise(out IEnumSTATDATA result) { result = null; return E_NOTIMPL; }

        // With this, Explorer pastes in the background instead of freezing its window.
        public void SetAsyncMode(bool async) { _async = async; }
        public void GetAsyncMode(out bool async) { async = _async; }
        public void StartOperation(IBindCtx reserved) { _inOperation = true; }
        public void InOperation(out bool busy) { busy = _inOperation; }
        public void EndOperation(int result, IBindCtx reserved, uint effects)
        {
            _inOperation = false;
            Ended(result >= 0 ? (int)effects : 0);
        }

        // ---- The transfer -----------------------------------------------------------------------------------

        /// <summary>The list is fetched anew for every paste, since the files may have changed since they were copied.</summary>
        private FileManifest Files()
        {
            lock (_gate)
            {
                bool pasting = _transfer != null && !_transfer.IsOver && (_inOperation || (_reader != null && _transfer.IdleMs < 30000));
                if (_files != null && (pasting || unchecked(Environment.TickCount - _filesFetched) < ManifestFreshMs)) return _files;
            }
            // Counting a big folder takes a while. Only then is there something worth showing already.
            var transfer = new Transfer(_remote.PeerName, _remote.Cut);
            using (new Timer(_ => Show(transfer), null, 700, Timeout.Infinite))
            {
                try
                {
                    FileManifest files = _remote.FetchManifest(transfer.Cancelling);
                    lock (_gate)
                    {
                        if (_transfer != null) _transfer.Set(TransferState.Cancelled, null); // abandoned
                        _files = files;
                        _filesFetched = Environment.TickCount;
                        _complete = new bool[files.Entries.Count];
                        _reader = null;
                        _transfer = transfer;
                        transfer.Begin(files);
                    }
                    return files;
                }
                catch (TransferException ex)
                {
                    transfer.Set(ex.Cancelled ? TransferState.Cancelled : TransferState.Failed, ex.Message);
                    Show(transfer);
                    throw new COMException(ex.Message, ERROR_CANCELLED);
                }
            }
        }

        private readonly HashSet<Transfer> _shown = new HashSet<Transfer>();

        private void Show(Transfer t)
        {
            lock (_shown) if (!_shown.Add(t)) return;
            _started(t);
        }

        private int Read(FileManifest files, int item, long offset, byte[] buffer, int count)
        {
            Transfer transfer;
            RemoteReader reader;
            lock (_gate)
            {
                if (files != _files) throw new COMException("Outdated paste.", ERROR_CANCELLED);
                // Pasting the same files once more, soon enough for the list to be still fresh.
                if (_transfer.State == TransferState.Done)
                {
                    _transfer = new Transfer(_remote.PeerName, _remote.Cut);
                    _transfer.Begin(files);
                    _complete = new bool[files.Entries.Count];
                    _reader = null;
                }
                transfer = _transfer;
                if (transfer.IsOver) throw new COMException("The paste was stopped.", ERROR_CANCELLED);
                if (_reader == null)
                {
                    RemoteReader opened = _reader = _remote.Open(files);
                    transfer.OnCancel = () => opened.Fail(new TransferException("Cancelled.", true));
                }
                reader = _reader;
            }
            Show(transfer);
            FileEntry entry = files.Entries[item];
            try
            {
                int n = reader.Read(item, offset, buffer, count);
                transfer.Progress(entry.Name, n);
                if (offset + n >= entry.Size) Completed(transfer, item);
                return n;
            }
            catch (TransferException ex)
            {
                transfer.Set(ex.Cancelled ? TransferState.Cancelled : TransferState.Failed, ex.Message);
                // Never a short read: Explorer would take it for the end and keep a truncated file. The dialog gives
                // the reason, so Explorer is told to stop quietly.
                throw new COMException(ex.Message, ERROR_CANCELLED);
            }
        }

        private void Completed(Transfer transfer, int item)
        {
            lock (_gate)
            {
                if (_complete[item]) return;
                _complete[item] = true;
                transfer.FileDone();
                if (!HasEverything()) return;
            }
            if (_remote.Cut || _inOperation) transfer.Set(TransferState.Finishing, null);
            else transfer.Set(TransferState.Done, Remark(transfer.Files));
        }

        private bool HasEverything()
        {
            for (int i = 0; i < _complete.Length; i++)
                if (!_complete[i] && !_files.Entries[i].IsFolder) return false;
            return true;
        }

        /// <summary>Explorer is finished. The effect is what it did with the files, 0 if nothing.</summary>
        private void Ended(int effect)
        {
            Transfer transfer;
            FileManifest files;
            bool everything;
            lock (_gate)
            {
                transfer = _transfer;
                files = _files;
                if (transfer == null || transfer.IsOver) return;
                everything = HasEverything();
            }
            if (effect == 0) transfer.Set(TransferState.Cancelled, null);
            else if (!_remote.Cut) transfer.Set(TransferState.Done, everything ? Remark(files) : "Some files were skipped.");
            else if ((effect & MoveEffect) == 0) transfer.Set(TransferState.Done, "The files were copied. The originals are still on " + _remote.PeerName + ".");
            else if (!everything) transfer.Set(TransferState.Done, "Some files were skipped, so the originals were kept on " + _remote.PeerName + ".");
            else
            {
                transfer.Set(TransferState.Finishing, null);
                _remote.FinishMove(files, kept =>
                {
                    if (kept == null)
                    {
                        transfer.Set(TransferState.Done, "No answer about the originals. Check whether they are still on " + _remote.PeerName + ".");
                        return;
                    }
                    transfer.Set(TransferState.Done, kept.Length == 0 ? null : "There are still originals on " + _remote.PeerName + ": " + kept);
                    if (kept.Length == 0) _moved();
                });
            }
        }

        private static string Remark(FileManifest files)
        {
            return files.SkippedLinks == 0 ? null : files.SkippedLinks + " links were left out.";
        }

        // ---- Plumbing ---------------------------------------------------------------------------------------

        /// <summary>FILEGROUPDESCRIPTORW. Without FD_PROGRESSUI, as the app shows its own progress.</summary>
        private static byte[] Describe(FileManifest files)
        {
            const uint FD_ATTRIBUTES = 4, FD_WRITESTIME = 0x20, FD_FILESIZE = 0x40, FD_UNICODE = 0x80000000;
            var data = new byte[4 + DescriptorSize * files.Entries.Count];
            using (var w = new BinaryWriter(new MemoryStream(data)))
            {
                w.Write(files.Entries.Count);
                foreach (FileEntry e in files.Entries)
                {
                    long start = w.BaseStream.Position;
                    w.Write(FD_ATTRIBUTES | FD_WRITESTIME | FD_UNICODE | (e.IsFolder ? 0 : FD_FILESIZE));
                    w.Write(new byte[16 + 8 + 8]); // class, icon size and position
                    w.Write((uint)(e.IsFolder ? FileAttributes.Directory : e.Attributes == 0 ? FileAttributes.Normal : e.Attributes));
                    w.Write(0L); w.Write(0L); // created, accessed
                    w.Write(FileTime(e.Modified));
                    w.Write((uint)(e.Size >> 32));
                    w.Write((uint)e.Size);
                    w.Write(Encoding.Unicode.GetBytes(e.Name));
                    w.BaseStream.Position = start + DescriptorSize;
                }
            }
            return data;
        }

        private static long FileTime(DateTime utc)
        {
            try { return utc.ToFileTimeUtc(); }
            catch (ArgumentOutOfRangeException) { return 0; }
        }

        private static IntPtr Global(byte[] data)
        {
            IntPtr h = GlobalAlloc(0x42, new UIntPtr((uint)data.Length)); // movable, zeroed
            if (h == IntPtr.Zero) throw new OutOfMemoryException();
            Marshal.Copy(data, 0, GlobalLock(h), data.Length);
            GlobalUnlock(h);
            return h;
        }

        private static short Format(string name) { return unchecked((short)RegisterClipboardFormat(name)); }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern uint RegisterClipboardFormat(string name);
        [DllImport("kernel32.dll")]
        private static extern IntPtr GlobalAlloc(uint flags, UIntPtr size);
        [DllImport("kernel32.dll")]
        private static extern IntPtr GlobalLock(IntPtr handle);
        [DllImport("kernel32.dll")]
        private static extern bool GlobalUnlock(IntPtr handle);
        [DllImport("ole32.dll")]
        private static extern void ReleaseStgMedium(ref STGMEDIUM medium);
        [DllImport("shell32.dll")]
        private static extern int SHCreateStdEnumFmtEtc(uint count, FORMATETC[] formats, out IEnumFORMATETC result);

        /// <summary>One file of the other PC as a read-only stream.</summary>
        [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
        private sealed class ItemStream : IStream
        {
            private const int STG_E_ACCESSDENIED = unchecked((int)0x80030005);
            private readonly RemoteFilesObject _owner;
            private readonly FileManifest _files;
            private readonly int _item;
            private long _position;

            public ItemStream(RemoteFilesObject owner, FileManifest files, int item) { _owner = owner; _files = files; _item = item; }

            public void Read(byte[] buffer, int count, IntPtr read)
            {
                int n = count == 0 ? 0 : _owner.Read(_files, _item, _position, buffer, count);
                _position += n;
                if (read != IntPtr.Zero) Marshal.WriteInt32(read, n);
            }

            public void Seek(long offset, int origin, IntPtr position)
            {
                long p = offset + (origin == 1 ? _position : origin == 2 ? _files.Entries[_item].Size : 0);
                if (p < 0) Marshal.ThrowExceptionForHR(unchecked((int)0x80030019)); // STG_E_SEEKERROR
                _position = p;
                if (position != IntPtr.Zero) Marshal.WriteInt64(position, p);
            }

            public void CopyTo(IStream target, long count, IntPtr read, IntPtr written)
            {
                var buffer = new byte[256 * 1024];
                long done = 0;
                while (done < count)
                {
                    int n = _owner.Read(_files, _item, _position, buffer, (int)Math.Min(buffer.Length, count - done));
                    if (n == 0) break;
                    target.Write(buffer, n, IntPtr.Zero);
                    _position += n;
                    done += n;
                }
                if (read != IntPtr.Zero) Marshal.WriteInt64(read, done);
                if (written != IntPtr.Zero) Marshal.WriteInt64(written, done);
            }

            public void Stat(out System.Runtime.InteropServices.ComTypes.STATSTG stat, int flags)
            {
                FileEntry e = _files.Entries[_item];
                stat = new System.Runtime.InteropServices.ComTypes.STATSTG { type = 2, cbSize = e.Size }; // STGTY_STREAM
                if ((flags & 1) == 0) stat.pwcsName = e.Name;
            }

            public void Write(byte[] buffer, int count, IntPtr written) { Marshal.ThrowExceptionForHR(STG_E_ACCESSDENIED); }
            public void SetSize(long size) { Marshal.ThrowExceptionForHR(STG_E_ACCESSDENIED); }
            public void Commit(int flags) { }
            public void Revert() { }
            public void LockRegion(long offset, long count, int type) { Marshal.ThrowExceptionForHR(E_NOTIMPL); }
            public void UnlockRegion(long offset, long count, int type) { Marshal.ThrowExceptionForHR(E_NOTIMPL); }
            public void Clone(out IStream copy) { copy = new ItemStream(_owner, _files, _item) { _position = _position }; }
        }
    }
}
