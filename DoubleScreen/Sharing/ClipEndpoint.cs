using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using DoubleScreen.Core;

namespace DoubleScreen.Sharing
{
    public delegate void Reply(Message answer, TransferException error);

    /// <summary>
    /// Both halves of clipboard sharing, without touching the Windows clipboard: serves what was copied here, and fetches
    /// what was copied on the other PC. The other PC can only read files that were copied here, by number, never by path.
    /// </summary>
    public sealed class ClipEndpoint : IDisposable
    {
        public const int MaxTextBytes = 16 * 1024 * 1024;
        private const int MaxManifestBytes = 64 * 1024 * 1024;
        private const int KindNothing = 0, KindText = 1, KindFiles = 2;
        private const int WholeContent = -1; // the item number for text and file lists

        private sealed class Served { public byte[] Content; public FileManifest Files; public string[] Paths; public bool Cut; }

        private readonly object _gate = new object();
        private readonly BlockingCollection<Action> _work = new BlockingCollection<Action>();
        private readonly Dictionary<int, Reply> _waiting = new Dictionary<int, Reply>();
        private readonly Dictionary<int, Served> _served = new Dictionary<int, Served>();
        private readonly List<int> _servedOrder = new List<int>(); // least recently used first
        private Action<Message> _send;
        private string _whyNoConnection = "The other PC is not connected.";
        private int _ids;
        private Message _offer;         // what was last copied here, or null if the other PC copied last
        private string[] _offeredPaths;
        private int _offeredAt;
        private int _remoteOffer;       // the newest one; an older text may still be on its way

        // Open file of the transfer that is being served. Used by the worker only.
        private FileStream _file;
        private FileEntry _fileEntry;

        public string PeerName { get; private set; }

        /// <summary>Raised on a background thread.</summary>
        public event Action<string> TextArrived;
        public event Action<RemoteFiles> FilesOffered;
        /// <summary>The other PC copied something that cannot be shared, or is gone.</summary>
        public event Action Withdrawn;
        /// <summary>Files cut here were pasted on the other PC and are gone from here.</summary>
        public event Action MovedAway;

        public ClipEndpoint()
        {
            new Thread(Work) { IsBackground = true, Name = "Clipboard files" }.Start();
        }

        private void Work()
        {
            const int KeepOpenMs = 3000;
            while (!_work.IsCompleted)
            {
                Action a;
                if (_work.TryTake(out a, _file == null ? Timeout.Infinite : KeepOpenMs)) a();
                else CloseFile(); // an abandoned transfer must not keep other programs from using the file
            }
        }

        public void Attach(Action<Message> send, string peerName)
        {
            lock (_gate)
            {
                _send = send;
                PeerName = peerName;
                if (_offer != null) SendOffer(); // the new connection does not know it
            }
        }

        public void Detach(string reason)
        {
            Reply[] waiting;
            lock (_gate)
            {
                if (_send == null) return;
                _send = null;
                _whyNoConnection = reason;
                waiting = new Reply[_waiting.Count];
                _waiting.Values.CopyTo(waiting, 0);
                _waiting.Clear();
            }
            foreach (Reply r in waiting) r(null, new TransferException(reason));
            Raise(Withdrawn);
        }

        private static void Raise(Action handler) { if (handler != null) handler(); }

        // ---- What was copied here ---------------------------------------------------------------------------

        public void OfferText(string text)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(text);
            if (bytes.Length == 0 || bytes.Length > MaxTextBytes) { OfferNothing(); return; }
            lock (_gate)
            {
                int id = Serve(new Served { Content = bytes });
                Offer(new Message { Type = MessageType.ClipOffer, B = KindText, D = id, L = bytes.Length }, null);
            }
        }

        public void OfferFiles(string[] paths, bool cut)
        {
            lock (_gate) Offer(new Message { Type = MessageType.ClipOffer, B = KindFiles, C = cut ? 1 : 0, L = paths.Length }, paths);
        }

        public void OfferNothing()
        {
            lock (_gate) Offer(new Message { Type = MessageType.ClipOffer, B = KindNothing }, null);
        }

        private void Offer(Message m, string[] paths)
        {
            m.A = ++_ids;
            _offer = m;
            _offeredPaths = paths;
            _offeredAt = Environment.TickCount;
            if (_send != null) SendOffer();
        }

        /// <summary>With its age: if something was copied on both PCs while they were disconnected, the newest wins on both.</summary>
        private void SendOffer()
        {
            _offer.Data = BitConverter.GetBytes(OfferAge);
            _send(_offer);
        }

        private int OfferAge { get { return unchecked(Environment.TickCount - _offeredAt) & int.MaxValue; } }

        private int Serve(Served s)
        {
            int id = ++_ids;
            _served[id] = s;
            _servedOrder.Add(id);
            while (_servedOrder.Count > 8) // a few, as one paste may overlap the next copy
            {
                _served.Remove(_servedOrder[0]);
                _servedOrder.RemoveAt(0);
            }
            return id;
        }

        // ---- Messages from the other PC ---------------------------------------------------------------------

        /// <summary>Called on the thread that also receives mouse and keyboard input, so it never waits for a disk.</summary>
        public void Handle(Message m)
        {
            switch (m.Type)
            {
                case MessageType.ClipOffer:
                    lock (_gate)
                    {
                        if (_offer != null && m.Data.Length == 4 && OfferAge < BitConverter.ToInt32(m.Data, 0)) break; // ours is newer
                        _offer = null;
                        _offeredPaths = null;
                        _remoteOffer = m.A;
                    }
                    if (m.B == KindText && m.L > 0 && m.L <= MaxTextBytes) new Thread(() => FetchText(m)) { IsBackground = true, Name = "Clipboard text" }.Start();
                    else if (m.B == KindFiles)
                    {
                        var h = FilesOffered;
                        if (h != null) h(new RemoteFiles(this, m.A, m.C != 0, PeerName));
                    }
                    else Raise(Withdrawn);
                    break;
                case MessageType.ClipManifest: Work(m, SendManifest); break;
                case MessageType.ClipRead: Work(m, SendBlock); break;
                case MessageType.ClipMoved: Work(m, RemoveMoved); break;
                case MessageType.ClipReady:
                case MessageType.ClipData:
                case MessageType.ClipMoveResult: Complete(m, null); break;
                case MessageType.ClipFail: Complete(m, new TransferException(Encoding.UTF8.GetString(m.Data))); break;
            }
        }

        private void Work(Message request, Func<Message, Message> handler)
        {
            Action job = () =>
            {
                Message answer;
                try { answer = handler(request); }
                catch (TransferException ex) { answer = Failure(ex.Message); }
                catch (Exception ex) { answer = Failure(ex.Message); } // disk and permission problems; the other PC shows them
                answer.A = request.A;
                lock (_gate) if (_send != null) _send(answer);
            };
            try { _work.Add(job); }
            catch (InvalidOperationException) { } // shutting down
        }

        private static Message Failure(string text) { return new Message { Type = MessageType.ClipFail, Data = Encoding.UTF8.GetBytes(text) }; }

        private Message SendManifest(Message m)
        {
            string[] paths;
            bool cut;
            lock (_gate)
            {
                if (_offer == null || _offer.A != m.B || _offeredPaths == null) throw new TransferException("These files are no longer on the clipboard.");
                paths = _offeredPaths;
                cut = _offer.C != 0;
            }
            FileManifest files = FileManifest.Build(paths);
            byte[] content = files.Encode();
            if (content.Length > MaxManifestBytes) throw new TransferException("There are too many files to copy at once.");
            lock (_gate)
                return new Message { Type = MessageType.ClipReady, B = Serve(new Served { Content = content, Files = files, Paths = paths, Cut = cut }), L = content.Length };
        }

        private Served Find(int id)
        {
            lock (_gate)
            {
                Served s;
                if (!_served.TryGetValue(id, out s)) throw new TransferException("These files are no longer on the clipboard.");
                _servedOrder.Remove(id);
                _servedOrder.Add(id);
                return s;
            }
        }

        private Message SendBlock(Message m)
        {
            Served s = Find(m.B);
            if (m.D <= 0 || m.D > RemoteReader.BlockSize || m.L < 0) throw new TransferException("Invalid request.");
            var data = new byte[m.D];
            if (m.C == WholeContent)
            {
                if (m.L + m.D > s.Content.Length) throw new TransferException("Invalid request.");
                Buffer.BlockCopy(s.Content, (int)m.L, data, 0, m.D);
            }
            else
            {
                if (s.Files == null || m.C < 0 || m.C >= s.Files.Entries.Count) throw new TransferException("Invalid request.");
                FileEntry e = s.Files.Entries[m.C];
                if (e != _fileEntry) OpenFile(e);
                _file.Position = m.L;
                int got = 0, n;
                while (got < data.Length && (n = _file.Read(data, got, data.Length - got)) > 0) got += n;
                if (got < data.Length) throw Changed(e);
                if (m.L + m.D == e.Size)
                {
                    CloseFile();
                    if (new FileInfo(e.Source).LastWriteTimeUtc != e.Modified) throw Changed(e);
                }
            }
            return new Message { Type = MessageType.ClipData, Data = data };
        }

        private void OpenFile(FileEntry e)
        {
            CloseFile();
            _file = new FileStream(e.Source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 256 * 1024, FileOptions.SequentialScan);
            _fileEntry = e;
            if (_file.Length != e.Size) throw Changed(e);
        }

        private void CloseFile()
        {
            if (_file != null) _file.Dispose();
            _file = null;
            _fileEntry = null;
        }

        private static TransferException Changed(FileEntry e) { return new TransferException(e.Name + " changed while it was being copied."); }

        /// <summary>
        /// The other PC has everything, so finish the cut. The originals are deleted for good, as when moving to another drive,
        /// so only if nothing changed since: this must never be how someone loses a file.
        /// </summary>
        private Message RemoveMoved(Message m)
        {
            Served s = Find(m.B);
            CloseFile();
            string kept = null;
            if (!s.Cut) kept = "they were copied, not cut";
            else if (s.Files.SkippedLinks > 0) kept = "they contain links, which were not copied";
            else if (!FileManifest.Build(s.Paths).SameAs(s.Files)) kept = "they changed in the meantime";
            else
            {
                FileEntry left = s.Files.DeleteSources();
                if (left != null) kept = left.Name + " is in use, protected or has changed";
                // Even if something is left, there is no longer a complete set to paste.
                lock (_gate) if (_offeredPaths == s.Paths) { _offer = null; _offeredPaths = null; }
                Raise(MovedAway);
            }
            return new Message { Type = MessageType.ClipMoveResult, Data = Encoding.UTF8.GetBytes(kept ?? "") };
        }

        // ---- Fetching from the other PC ---------------------------------------------------------------------

        /// <summary>Sends a request; the reply comes on a background thread.</summary>
        public int Ask(Message request, Reply reply)
        {
            string why;
            lock (_gate)
            {
                why = _whyNoConnection;
                request.A = ++_ids;
                if (_send != null)
                {
                    _waiting[request.A] = reply;
                    _send(request);
                    return request.A;
                }
            }
            ThreadPool.QueueUserWorkItem(_ => reply(null, new TransferException(why)));
            return request.A;
        }

        public void Forget(int id) { lock (_gate) _waiting.Remove(id); }

        private void Complete(Message m, TransferException error)
        {
            Reply reply;
            lock (_gate)
            {
                if (!_waiting.TryGetValue(m.A, out reply)) return;
                _waiting.Remove(m.A);
            }
            reply(m, error);
        }

        /// <summary>Sends a request and waits for its answer, however long the other PC needs, unless cancelled or disconnected.</summary>
        public Message AskAndWait(Message request, WaitHandle cancel)
        {
            using (var done = new ManualResetEvent(false))
            {
                Message answer = null;
                TransferException error = null;
                int id = Ask(request, (m, e) => { answer = m; error = e; try { done.Set(); } catch (ObjectDisposedException) { } });
                if (WaitHandle.WaitAny(new[] { done, cancel }) == 1)
                {
                    Forget(id);
                    throw new TransferException("Cancelled.", true);
                }
                if (error != null) throw error;
                return answer;
            }
        }

        public byte[] FetchContent(int manifest, long length)
        {
            if (length < 0 || length > MaxManifestBytes) throw new TransferException("The other PC sent an invalid size.");
            var content = new byte[length];
            new RemoteReader(this, manifest, WholeContent, new[] { length }).Read(WholeContent, 0, content, content.Length);
            return content;
        }

        private void FetchText(Message offer)
        {
            try
            {
                string text = Encoding.UTF8.GetString(FetchContent(offer.D, offer.L));
                lock (_gate) if (_remoteOffer != offer.A || _offer != null) return; // something newer was copied
                var h = TextArrived;
                if (h != null) h(text);
            }
            catch (TransferException ex) { Log.Write("Copied text did not arrive: " + ex.Message); }
        }

        public void Dispose()
        {
            Detach("DoubleScreen was paused.");
            _work.Add(CloseFile);
            _work.CompleteAdding();
        }
    }

    /// <summary>Files that were copied or cut on the other PC.</summary>
    public sealed class RemoteFiles
    {
        private readonly ClipEndpoint _endpoint;
        private readonly int _offer;
        public readonly bool Cut;
        public readonly string PeerName;

        internal RemoteFiles(ClipEndpoint endpoint, int offer, bool cut, string peerName)
        {
            _endpoint = endpoint; _offer = offer; Cut = cut; PeerName = peerName;
        }

        public FileManifest FetchManifest(WaitHandle cancel)
        {
            Message ready = _endpoint.AskAndWait(new Message { Type = MessageType.ClipManifest, B = _offer }, cancel);
            return FileManifest.Decode(ready.B, _endpoint.FetchContent(ready.B, ready.L));
        }

        public RemoteReader Open(FileManifest files)
        {
            var sizes = new long[files.Entries.Count];
            for (int i = 0; i < sizes.Length; i++) sizes[i] = files.Entries[i].Size;
            return new RemoteReader(_endpoint, files.Id, 0, sizes);
        }

        /// <summary>Removes the originals after a cut. The answer is empty, the reason why they were kept, or null if unknown.</summary>
        public void FinishMove(FileManifest files, Action<string> done)
        {
            _endpoint.Ask(new Message { Type = MessageType.ClipMoved, B = files.Id },
                (m, error) => done(error != null ? null : Encoding.UTF8.GetString(m.Data)));
        }
    }
}
