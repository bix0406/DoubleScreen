using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using DoubleScreen.Core;
using DoubleScreen.Sharing;
using Message = DoubleScreen.Core.Message;

namespace DoubleScreen.Tests
{
    internal static partial class Program
    {
        /// <summary>A folder that is deleted afterwards.</summary>
        private sealed class TempFolder : IDisposable
        {
            public readonly string Root = Path.Combine(Path.GetTempPath(), "DoubleScreen.Tests-" + Guid.NewGuid().ToString("N"));
            public TempFolder() { Directory.CreateDirectory(Root); }
            public string File(string name, int size, int seed = 1)
            {
                string path = Path.Combine(Root, name);
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                var data = new byte[size];
                new Random(seed).NextBytes(data);
                System.IO.File.WriteAllBytes(path, data);
                return path;
            }
            public void Dispose() { Directory.Delete(Root, true); }
        }

        /// <summary>Two PCs' worth of clipboard sharing, joined by encoded messages on a thread per direction.</summary>
        private sealed class ClipPair : IDisposable
        {
            public readonly ClipEndpoint Here = new ClipEndpoint(), There = new ClipEndpoint();
            private readonly BlockingCollection<byte[]> _toHere = new BlockingCollection<byte[]>(), _toThere = new BlockingCollection<byte[]>();
            public volatile RemoteFiles Offered;
            public volatile string Text;
            public volatile bool Withdrawn;
            public Action<Message> OnRequest;

            public ClipPair()
            {
                Here.FilesOffered += f => Offered = f;
                Here.TextArrived += t => Text = t;
                Here.Withdrawn += () => Withdrawn = true;
                Pump(_toHere, Here, null);
                Pump(_toThere, There, m => { if (OnRequest != null) OnRequest(m); });
                Connect();
            }

            public void Connect()
            {
                lock (_connecting) // neither side hears from the other before both are attached
                {
                Here.Attach(m => _toThere.Add(m.Encode()), "There");
                There.Attach(m => _toHere.Add(m.Encode()), "Here");
                }
            }

            private readonly object _connecting = new object();

            private void Pump(BlockingCollection<byte[]> from, ClipEndpoint to, Action<Message> before)
            {
                new Thread(() =>
                {
                    foreach (byte[] data in from.GetConsumingEnumerable())
                    {
                        Message m = Message.Decode(data);
                        if (before != null) before(m);
                        lock (_connecting) { }
                        to.Handle(m);
                    }
                }) { IsBackground = true }.Start();
            }

            public RemoteFiles Copy(bool cut, params string[] paths)
            {
                Offered = null;
                There.OfferFiles(paths, cut);
                Eventually(() => Offered != null, "offer");
                return Offered;
            }

            public void Dispose()
            {
                Here.Dispose(); There.Dispose();
                _toHere.CompleteAdding(); _toThere.CompleteAdding();
            }
        }

        private static readonly ManualResetEvent Never = new ManualResetEvent(false);

        private static byte[] ReadAll(RemoteReader reader, int item, long size, int chunk = 50000)
        {
            var all = new MemoryStream();
            var buffer = new byte[chunk];
            int n;
            while ((n = reader.Read(item, all.Length, buffer, buffer.Length)) > 0) all.Write(buffer, 0, n);
            Check(all.Length == size, "item " + item + " has " + size + " bytes, got " + all.Length);
            return all.ToArray();
        }

        private static string Failure(Action action)
        {
            try { action(); }
            catch (TransferException ex) { return ex.Message; }
            return null;
        }

        private static void ClipTransferTest()
        {
            using (var dir = new TempFolder())
            using (var pair = new ClipPair())
            {
                foreach (string text in new[] { "B\u00FCro \u65E5\u672C\u8A9E \uD83D\uDE00\r\nline", new string('x', 3000000) + "end" })
                {
                    pair.There.OfferText(text);
                    Eventually(() => pair.Text == text, "text of " + text.Length);
                }

                dir.File(@"tree\big.bin", 7000001, 3);
                dir.File(@"tree\empty.txt", 0);
                dir.File("tree\\sub\\B\u00FCro.txt", 11);
                for (int i = 0; i < 300; i++) dir.File(@"tree\many\" + i + ".txt", i, i);
                Directory.CreateDirectory(Path.Combine(dir.Root, @"tree\nothing"));
                string single = dir.File("single.dat", 32768, 9);
                RemoteFiles remote = pair.Copy(false, Path.Combine(dir.Root, "tree"), single);
                FileManifest files = remote.FetchManifest(Never);
                Check(files.Entries.Count == 308 && files.Entries.Any(e => e.Name == @"tree\nothing" && e.IsFolder), "list, got " + files.Entries.Count);
                RemoteReader reader = remote.Open(files);
                for (int i = 0; i < files.Entries.Count; i++)
                {
                    FileEntry e = files.Entries[i];
                    if (!e.IsFolder) Check(ReadAll(reader, i, e.Size).SequenceEqual(File.ReadAllBytes(Path.Combine(dir.Root, e.Name))), e.Name + " is identical");
                }
                // Out of order, as another program than Explorer might do.
                int big = files.Entries.FindIndex(e => e.Name.EndsWith("big.bin"));
                byte[] expected = File.ReadAllBytes(Path.Combine(dir.Root, files.Entries[big].Name)), part = new byte[100000];
                foreach (int at in new[] { 6000000, 10, 3333333, 50 })
                    Check(reader.Read(big, at, part, part.Length) == part.Length && part.SequenceEqual(expected.Skip(at).Take(part.Length)), "jump to " + at);

                // Eight more copies meanwhile must not end a running paste.
                for (int i = 0; i < 20; i++) { pair.There.OfferText("t" + i); reader.Read(big, i * 200000, part, part.Length); }
                Eventually(() => pair.Text == "t19", "last text");
            }
        }

        private static void ClipCutTest()
        {
            using (var dir = new TempFolder())
            using (var pair = new ClipPair())
            {
                string a = dir.File("a.txt", 100), b = dir.File(@"folder\b.txt", 100), folder = Path.GetDirectoryName(b);
                Func<RemoteFiles, FileManifest, string> finish = (r, m) =>
                {
                    string result = null;
                    r.FinishMove(m, kept => result = kept ?? "unknown");
                    Eventually(() => result != null, "answer to the move");
                    return result;
                };
                RemoteFiles copied = pair.Copy(false, a);
                Check(finish(copied, copied.FetchManifest(Never)) != "" && File.Exists(a), "copied files are never removed");

                RemoteFiles cut = pair.Copy(true, a, folder);
                FileManifest files = cut.FetchManifest(Never);
                dir.File(@"folder\new.txt", 5); // arrived after the list was made, so the other PC does not have it
                Check(finish(cut, files).Contains("changed") && File.Exists(a) && File.Exists(b), "changed folder is kept");

                files = cut.FetchManifest(Never);
                File.AppendAllText(a, "more");
                Check(finish(cut, files).Contains("changed") && File.Exists(a) && File.Exists(b), "changed file is kept");

                File.SetAttributes(b, FileAttributes.ReadOnly);
                files = cut.FetchManifest(Never);
                Check(finish(cut, files) == "" && !File.Exists(a) && !Directory.Exists(folder), "unchanged ones are removed");
                Check(Directory.Exists(dir.Root), "the folder they were in stays");
                Check(Failure(() => cut.FetchManifest(Never)) != null, "a finished cut cannot be pasted again");

                // One that is in use stays, and is named. The rest is gone.
                dir.File("a.txt", 100);
                dir.File(@"folder\b.txt", 100);
                cut = pair.Copy(true, a, folder);
                files = cut.FetchManifest(Never);
                using (new FileStream(b, FileMode.Open, FileAccess.Read, FileShare.Read))
                    Check(finish(cut, files).StartsWith(@"folder\b.txt is in use") && File.Exists(b) && !File.Exists(a), "file in use is left");

                // Too late for the comparison, but still not lost.
                dir.File(@"folder\c.txt", 100);
                FileManifest list = FileManifest.Build(new[] { folder });
                string late = dir.File(@"folder\late.txt", 5);
                File.AppendAllText(b, "more");
                Check(list.DeleteSources() != null && File.Exists(late) && File.Exists(b) && !File.Exists(Path.Combine(folder, "c.txt")), "only what is listed and unchanged is deleted");
            }
        }

        private static void ClipFailureTest()
        {
            using (var dir = new TempFolder())
            using (var pair = new ClipPair())
            {
                string path = dir.File("a.bin", 20000000);
                RemoteFiles remote = pair.Copy(false, path);
                FileManifest files = remote.FetchManifest(Never);
                RemoteReader reader = remote.Open(files);
                var buffer = new byte[32768];
                reader.Read(0, 0, buffer, buffer.Length);
                using (FileStream f = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite)) f.SetLength(1000000);
                string error = Failure(() => ReadAll(reader, 0, 20000000));
                Check(error != null && error.Contains("changed"), "shortened file is noticed, got " + error);

                Eventually(() => { try { new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None).Dispose(); return true; } catch (IOException) { return false; } },
                    "file released after an abandoned transfer", 8000);
                dir.File("a.bin", 20000000);
                files = remote.FetchManifest(Never);
                reader = remote.Open(files);
                reader.Read(0, 0, buffer, buffer.Length);
                pair.OnRequest = m => Thread.Sleep(20); // slow, so the next two strike in the middle
                RemoteReader stopped = reader;
                ThreadPool.QueueUserWorkItem(_ => { Thread.Sleep(200); stopped.Fail(new TransferException("Cancelled.", true)); });
                Check(Failure(() => ReadAll(stopped, 0, 20000000)) == "Cancelled.", "cancel ends a waiting read");

                reader = remote.Open(files);
                ThreadPool.QueueUserWorkItem(_ => { Thread.Sleep(200); pair.Here.Detach("Lost."); });
                string lost = Failure(() => ReadAll(reader, 0, 20000000));
                Check(lost == "Lost.", "lost connection ends it with the reason, got " + lost);
                Eventually(() => pair.Withdrawn, "files taken off the clipboard");
                Check(Failure(() => remote.FetchManifest(Never)) != null, "no paste without a connection");
                pair.OnRequest = null;

                pair.Connect();
                pair.There.OfferFiles(new[] { Path.Combine(dir.Root, "gone.txt") }, false);
                Eventually(() => pair.Offered != remote, "offer of a missing file");
                Check(Failure(() => pair.Offered.FetchManifest(Never)) != null, "missing file is reported");
                string locked = dir.File("locked.txt", 10);
                using (new FileStream(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    remote = pair.Copy(false, locked);
                    files = remote.FetchManifest(Never);
                    Check(Failure(() => ReadAll(remote.Open(files), 0, 10)) != null, "locked file is reported");
                }
            }
        }

        private static void ClipRefusalTest()
        {
            foreach (string bad in new[] { "", @"..\a", @"a\..\..\b", @"C:\a", "C:a", @"\a", @"\\pc\share", "a/b", "a.", "a ", @"a\", "a:stream", "a\0b", new string('a', 260) })
                Check(!FileManifest.IsSafeName(bad), "refuse " + bad);
            foreach (string good in new[] { "a", @"a\b.txt", ".hidden", "..a", "B\u00FCro" }) Check(FileManifest.IsSafeName(good), "accept " + good);

            var manifest = new FileManifest();
            manifest.Entries.Add(new FileEntry { Name = @"..\evil.exe" });
            byte[] encoded = manifest.Encode();
            Check(Failure(() => FileManifest.Decode(1, encoded)) != null, "list with an unsafe name is refused");
            var random = new Random(2);
            for (int i = 0; i < 5000; i++)
            {
                var junk = (byte[])encoded.Clone();
                junk[random.Next(junk.Length)] = (byte)random.Next(256);
                Failure(() => FileManifest.Decode(1, junk));
            }

            using (var dir = new TempFolder())
            using (var pair = new ClipPair())
            {
                string a = dir.File("a.txt", 100);
                FileManifest files = pair.Copy(true, a).FetchManifest(Never);
                Action<Message> refused = m => Check(Failure(() => pair.Here.AskAndWait(m, Never)) != null, "request refused");
                refused(new Message { Type = MessageType.ClipRead, B = files.Id, C = 1, D = 10 });
                refused(new Message { Type = MessageType.ClipRead, B = files.Id, C = -2, D = 10 });
                refused(new Message { Type = MessageType.ClipRead, B = files.Id, C = 0, D = 10, L = 95 });
                refused(new Message { Type = MessageType.ClipRead, B = files.Id, C = 0, D = 10, L = -1 });
                refused(new Message { Type = MessageType.ClipRead, B = files.Id, C = 0, D = int.MaxValue });
                refused(new Message { Type = MessageType.ClipRead, B = files.Id, C = -1, D = 10, L = long.MaxValue - 5 });
                refused(new Message { Type = MessageType.ClipRead, B = 9999, D = 10 });
                refused(new Message { Type = MessageType.ClipManifest, B = 9999 });
                refused(new Message { Type = MessageType.ClipMoved, B = 9999 });
                Check(File.Exists(a), "nothing removed");
            }
        }

        private static void ClipNewestTest()
        {
            using (var pair = new ClipPair())
            {
                string there = null;
                pair.There.TextArrived += t => there = t;
                pair.Here.Detach("x"); pair.There.Detach("x");
                pair.There.OfferText("older");
                Thread.Sleep(300);
                pair.Here.OfferText("newer");
                pair.Connect();
                Eventually(() => there == "newer", "newest text arrives");
                Thread.Sleep(300);
                Check(pair.Text == null, "older text does not replace the newer");
            }
        }

        /// <summary>Over a real encrypted link: speed, and what a transfer does to the pointer.</summary>
        private static void ClipPriorityTest()
        {
            int port = FreePort();
            using (var dir = new TempFolder())
            using (var here = new ClipEndpoint())
            using (var there = new ClipEndpoint())
            using (Link a = MakeController(true, port))
            using (var b = new Link(new LinkOptions
            {
                Role = Role.Controlled, LoopbackOnly = true, Host = "127.0.0.1", Port = port, PairingCode = Code, Name = "B", Screens = DoubleScreen.Input.Native.GetScreens
            }))
            {
                RemoteFiles offered = null;
                here.FilesOffered += f => offered = f;
                var delays = new ConcurrentBag<double>();
                var clock = Stopwatch.StartNew();
                a.Connected += s => there.Attach(s.Send, "a");
                b.Connected += s => here.Attach(s.Send, "b");
                a.Received += (s, m) => { if (m.IsClipboard) there.Handle(m); };
                b.Received += (s, m) =>
                {
                    if (m.IsClipboard) here.Handle(m);
                    else if (m.Type == MessageType.Move) delays.Add(clock.Elapsed.TotalMilliseconds - m.A / 100.0);
                };
                there.OfferFiles(new[] { dir.File("big.bin", 150000000) }, false); // before connecting: must still arrive
                a.Start(); b.Start();
                Eventually(() => offered != null, "offer after connecting", 20000);
                FileManifest files = offered.FetchManifest(Never);
                RemoteReader reader = offered.Open(files);
                bool done = false;
                var mover = new Thread(() =>
                {
                    while (!done) { a.Send(Message.Move(new PointI((int)(clock.Elapsed.TotalMilliseconds * 100), 0))); Thread.Sleep(5); }
                });
                mover.Start();
                double start = clock.Elapsed.TotalSeconds;
                try
                {
                    var buffer = new byte[262144];
                    long at = 0;
                    int n;
                    while ((n = reader.Read(0, at, buffer, buffer.Length)) > 0) at += n;
                    Check(at == 150000000, "all of it");
                }
                finally { done = true; mover.Join(); }
                double seconds = clock.Elapsed.TotalSeconds - start;
                double[] sorted = delays.OrderBy(d => d).ToArray();
                double typical = sorted[sorted.Length / 2], slow = sorted[(int)(sorted.Length * 0.95)];
                Console.WriteLine("      {0:N0} MB/s, pointer delay {1:N1} ms typical, {2:N1} ms at worst 5%, {3} moves", 150 / seconds, typical, slow, sorted.Length);
                Check(typical < 60 && slow < 200, "pointer stays usable");
            }
        }

        // ---- Real Windows clipboard, pasted by the Windows shell. Changes this PC's clipboard for some seconds. ----

        private static int PasteMain()
        {
            if (!WaitForIdle(150)) // and every test below ends by itself: killing this would lose what was on the clipboard
            {
                Console.WriteLine("SKIPPED: someone is using this PC. Run again with hands off.");
                return 2;
            }
            _quietSince = LastInput();
            int result = 0;
            var thread = new Thread(() =>
            {
                string text = Clipboard.ContainsText() ? Clipboard.GetText() : null;
                var files = Clipboard.ContainsFileDropList() ? Clipboard.GetFileDropList() : null;
                IDataObject before = Clipboard.GetDataObject();
                if (text == null && files == null && before != null && before.GetFormats().Length > 0)
                {
                    Console.WriteLine("SKIPPED: the clipboard holds something that could not be put back afterwards.");
                    result = 2;
                    return;
                }
                object effect = files == null ? null : before.GetData("Preferred DropEffect");
                try
                {
                    Run("Paste: text both ways, private text stays", PasteTextTest);
                    Action<string, Action> next = (name, test) => { if (LastInput() == _quietSince) Run(name, test); };
                    next("Paste: copied files and folders, in another process", () => PasteFilesTest(false));
                    next("Paste: cut files and folders, originals deleted", () => PasteFilesTest(true));
                    next("Paste: cancel in the middle", PasteCancelTest);
                    next("Paste: whole app with its dialog", PasteAppTest);
                }
                finally
                {
                    if (!ClipboardIsOurs()) Console.WriteLine("      the clipboard was used meanwhile, so it is left as it is");
                    else if (files != null)
                    {
                        var data = new DataObject();
                        data.SetFileDropList(files);
                        if (effect != null) data.SetData("Preferred DropEffect", effect);
                        Clipboard.SetDataObject(data, true);
                    }
                    else if (!string.IsNullOrEmpty(text)) Clipboard.SetDataObject(text, true);
                    else Clipboard.Clear();
                }
                if (LastInput() != _quietSince) Console.WriteLine("DISTURBED: someone used this PC meanwhile, so failures do not count. Run again with hands off.");
                Console.WriteLine("{0} passed, {1} failed", _passed, _failed);
                result = _failed == 0 ? 0 : 1;
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();
            return result;
        }

        /// <summary>The app's real clipboard side, joined to an endpoint that plays the other PC.</summary>
        private sealed class BridgePair : IDisposable
        {
            public readonly ClipboardBridge Bridge = new ClipboardBridge();
            public readonly ClipEndpoint Other = new ClipEndpoint();
            private readonly BlockingCollection<Action> _messages = new BlockingCollection<Action>();
            public volatile Transfer Transfer;
            public volatile string OtherText;
            public volatile RemoteFiles OtherFiles;
            public int DelayMs;

            public BridgePair()
            {
                Bridge.TransferStarted += t => Transfer = t;
                Other.TextArrived += t => OtherText = t;
                Other.FilesOffered += f => OtherFiles = f;
                Bridge.Attach(m => _messages.Add(() => Other.Handle(Message.Decode(m.Encode()))), "OTHER");
                Other.Attach(m => _messages.Add(() => Bridge.Handle(Message.Decode(m.Encode()))), "THIS");
                new Thread(() => { foreach (Action a in _messages.GetConsumingEnumerable()) { if (DelayMs > 0) Thread.Sleep(DelayMs); a(); } }) { IsBackground = true }.Start();
            }

            public void Dispose() { Bridge.Dispose(); Other.Dispose(); _messages.CompleteAdding(); }
        }

        /// <summary>
        /// The Paste command of a folder window, carried out by Explorer itself. Run in a process of its own, as it may not return at once.
        /// </summary>
        private static int PasteInto(string folder)
        {
            var thread = new Thread(() =>
            {
                dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application"));
                Process.Start(new ProcessStartInfo("explorer.exe", "\"" + folder + "\"") { WindowStyle = ProcessWindowStyle.Minimized }).Dispose();
                dynamic window = null;
                for (int i = 0; i < 100 && window == null; i++)
                {
                    Thread.Sleep(100);
                    foreach (dynamic w in shell.Windows())
                    {
                        try { if (string.Equals((string)w.Document.Folder.Self.Path, folder, StringComparison.OrdinalIgnoreCase)) window = w; }
                        catch (Exception) { } // windows of other kinds
                    }
                }
                if (window == null) { Console.Error.WriteLine("no Explorer window"); return; }
                try { window.Document.Folder.Self.InvokeVerb("Paste"); }
                catch (Exception ex) { Console.Error.WriteLine("Paste: " + ex.Message); }
                Console.In.ReadToEnd(); // until the test is done with it
                window.Quit();
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();
            return 0;
        }

        private static Process StartPaste(string folder)
        {
            return Process.Start(new ProcessStartInfo(typeof(Program).Assembly.Location, "--paste-into \"" + folder + "\"")
            {
                UseShellExecute = false, RedirectStandardInput = true, CreateNoWindow = true
            });
        }

        private static void PumpUntil(Func<bool> condition, string what, int ms = 15000)
        {
            Eventually(() =>
            {
                Application.DoEvents();
                if (LastInput() != _quietSince) throw new Exception("Stopped: someone is using this PC.");
                return condition();
            }, what, ms);
        }

        private static int _quietSince;

        private static int LastInput()
        {
            var info = new DoubleScreen.Input.Native.LASTINPUTINFO { Size = Marshal.SizeOf(typeof(DoubleScreen.Input.Native.LASTINPUTINFO)) };
            DoubleScreen.Input.Native.GetLastInputInfo(ref info);
            return info.Time;
        }

        private static bool ClipboardIsOurs()
        {
            IDataObject now = Clipboard.GetDataObject();
            if (now == null || now.GetFormats().Length == 0 || now.GetDataPresent(RemoteFilesObject.MarkerFormat) || now.GetDataPresent("FileGroupDescriptorW")) return true;
            if (Clipboard.ContainsFileDropList()) return Clipboard.GetFileDropList().Cast<string>().All(f => f.Contains("DoubleScreen.Tests-"));
            string text = Clipboard.GetText();
            return text.StartsWith("from this PC ") || text == "private test text";
        }

        private static void PasteTextTest()
        {
            using (var pair = new BridgePair())
            {
                string one = "from the other PC " + Guid.NewGuid(), two = "from this PC " + Guid.NewGuid();
                pair.Other.OfferText(one);
                PumpUntil(() => Clipboard.ContainsText() && Clipboard.GetText() == one, "text on the clipboard");
                Thread.Sleep(400);
                Check(pair.OtherText == null, "text is not sent back");
                Clipboard.SetDataObject(two, true);
                PumpUntil(() => pair.OtherText == two, "text on the other PC");
                var secret = new DataObject();
                secret.SetData(DataFormats.UnicodeText, "private test text");
                secret.SetData("CanIncludeInClipboardHistory", new MemoryStream(new byte[4]));
                Clipboard.SetDataObject(secret, true);
                Thread.Sleep(600);
                Check(pair.OtherText == two, "private text stays here");

                using (var dir = new TempFolder())
                {
                    var cut = new DataObject();
                    cut.SetData(DataFormats.FileDrop, new[] { dir.File("x.txt", 5) });
                    cut.SetData("Preferred DropEffect", new MemoryStream(new byte[] { 2, 0, 0, 0 }));
                    Clipboard.SetDataObject(cut, true);
                    PumpUntil(() => pair.OtherFiles != null, "files offered to the other PC");
                    Check(pair.OtherFiles.Cut && pair.OtherFiles.FetchManifest(Never).Entries.Single().Name == "x.txt", "offered as cut");
                }
            }
        }

        private static void PasteFilesTest(bool cut)
        {
            using (var from = new TempFolder())
            using (var to = new TempFolder())
            using (var pair = new BridgePair())
            {
                from.File(@"tree\big.bin", cut ? 3000000 : 200000000, 4);
                from.File(@"tree\empty.txt", 0);
                from.File("tree\\sub\\B\u00FCro.txt", 1234);
                for (int i = 0; i < 200; i++) from.File(@"tree\many\" + i + ".txt", i * 10 + 1, i);
                Directory.CreateDirectory(Path.Combine(from.Root, @"tree\nothing"));
                string hidden = from.File(@"tree\hidden.txt", 7), single = from.File("single.dat", 32768, 9);
                File.SetLastWriteTimeUtc(single, new DateTime(2001, 2, 3, 4, 5, 6, DateTimeKind.Utc));
                File.SetAttributes(hidden, FileAttributes.Hidden | FileAttributes.Archive);
                string tree = Path.Combine(from.Root, "tree");
                Dictionary<string, string> expected = Snapshot(from.Root);

                pair.Other.OfferFiles(new[] { tree, single }, cut);
                PumpUntil(() => Clipboard.GetDataObject().GetDataPresent(RemoteFilesObject.MarkerFormat), "files on the clipboard");
                var clock = Stopwatch.StartNew();
                using (Process paste = StartPaste(to.Root))
                {
                    try { PumpUntil(() => pair.Transfer != null && pair.Transfer.IsOver, "paste finished", 12000); }
                    catch
                    {
                        Transfer x = pair.Transfer;
                        Console.WriteLine("      " + (x == null ? "never started" : x.State + ", " + x.FilesDone + "/" + x.FileCount + " files, " + x.BytesDone + "/" + x.TotalBytes + " bytes, idle " + x.IdleMs + " ms"));
                        Console.WriteLine("      arrived: " + string.Join(", ", Directory.GetFileSystemEntries(to.Root, "*", SearchOption.AllDirectories).Take(8).Select(f => f.Substring(to.Root.Length))));
                        throw;
                    }
                    finally { paste.StandardInput.Close(); if (!paste.WaitForExit(5000)) paste.Kill(); }
                }
                Transfer t = pair.Transfer;
                Console.WriteLine("      {0}, {1}/{2} files, {3:N0} MB/s, message: {4}", t.State, t.FilesDone, t.FileCount, t.TotalBytes / 1e6 / clock.Elapsed.TotalSeconds, t.Message ?? "none");
                Dictionary<string, string> got = Snapshot(to.Root);
                foreach (var e in expected) Check(got.ContainsKey(e.Key) && got[e.Key] == e.Value, e.Key + ": " + e.Value + ", got " + (got.ContainsKey(e.Key) ? got[e.Key] : "nothing"));
                Check(got.Count == expected.Count && t.State == TransferState.Done && t.Message == null && t.FilesDone == t.FileCount, "everything and nothing else");
                if (!cut) { Check(Directory.Exists(tree) && File.Exists(single), "copied originals stay"); return; }
                Check(!Directory.Exists(tree) && !File.Exists(single), "cut originals are gone");
                PumpUntil(() => !Clipboard.GetDataObject().GetDataPresent(RemoteFilesObject.MarkerFormat), "clipboard emptied after the move");
                Check(RemoveFromRecycleBin(from.Root) == 0, "originals did not go to the Recycle Bin");
            }
        }

        /// <summary>The real program, connected over the real link, showing its dialog. --shots DIR saves pictures of it.</summary>
        private static void PasteAppTest()
        {
            string[] args = Environment.GetCommandLineArgs();
            int shots = Array.IndexOf(args, "--shots");
            string bin = Path.GetDirectoryName(typeof(Program).Assembly.Location);
            string app = Path.GetFullPath(Path.Combine(bin, @"..\..\..\DoubleScreen\bin", Path.GetFileName(bin), "DoubleScreen.exe"));
            int port = FreePort();
            using (var from = new TempFolder())
            using (var to = new TempFolder())
            using (var other = new ClipEndpoint())
            using (Link link = MakeController(true, port))
            {
                link.Connected += s => other.Attach(s.Send, s.PeerName);
                link.Received += (s, m) => { if (m.IsClipboard) other.Handle(m); };
                link.Start();
                string config = Path.Combine(from.Root, "settings.xml");
                Settings(Role.Controlled, false, port).Save(config);
                using (Process p = Process.Start(new ProcessStartInfo(app, "--tray --config \"" + config + "\"") { UseShellExecute = false }))
                {
                    try
                    {
                        for (int i = 0; i < 40; i++) from.File(@"Holiday photos\IMG_" + (1000 + i) + ".jpg", 6000000, i);
                        other.OfferFiles(new[] { Path.Combine(from.Root, "Holiday photos") }, false);
                        PumpUntil(() => Clipboard.GetDataObject().GetDataPresent(RemoteFilesObject.MarkerFormat), "app puts the files on the clipboard");
                        using (Process explorer = StartPaste(to.Root))
                        {
                            try
                            {
                                PumpUntil(() => Dialog(p) != IntPtr.Zero, "dialog appears");
                                Thread.Sleep(1800);
                                if (shots > 0) Shoot(Dialog(p), Path.Combine(args[shots + 1], "running.png"));
                                PumpUntil(() => Directory.GetFiles(to.Root, "*", SearchOption.AllDirectories).Length == 40 && TitleOf(Dialog(p)) == "DoubleScreen", "all files", 20000);
                                Thread.Sleep(500);
                                if (shots > 0) Shoot(Dialog(p), Path.Combine(args[shots + 1], "done.png"));
                                PumpUntil(() => Dialog(p) == IntPtr.Zero, "dialog goes away by itself");
                            }
                            finally { explorer.StandardInput.Close(); if (!explorer.WaitForExit(5000)) explorer.Kill(); }
                        }
                        Dictionary<string, string> want = Snapshot(Path.Combine(from.Root, "Holiday photos")), got = Snapshot(Path.Combine(to.Root, "Holiday photos"));
                        Check(want.Count == got.Count && want.All(e => got[e.Key] == e.Value), "identical files");

                        string movie = from.File("Recording.mp4", 300000000);
                        other.OfferFiles(new[] { movie }, true);
                        Thread.Sleep(1000);
                        using (Process explorer = StartPaste(to.Root))
                        {
                            try
                            {
                                PumpUntil(() => Dialog(p) != IntPtr.Zero, "dialog appears again");
                                Thread.Sleep(500);
                                using (var f = new FileStream(movie, FileMode.Open, FileAccess.Write, FileShare.ReadWrite)) f.SetLength(1000);
                                PumpUntil(() => TitleOf(Dialog(p)) == "DoubleScreen", "failure shown", 10000);
                                Thread.Sleep(4000);
                                Check(Dialog(p) != IntPtr.Zero, "failure stays until read");
                                if (shots > 0) Shoot(Dialog(p), Path.Combine(args[shots + 1], "failed.png"));
                                Check(File.Exists(movie) && !File.Exists(Path.Combine(to.Root, "Recording.mp4")), "original kept, no broken copy");
                            }
                            finally { explorer.StandardInput.Close(); if (!explorer.WaitForExit(5000)) explorer.Kill(); }
                        }
                    }
                    finally
                    {
                        p.Kill();
                        p.WaitForExit();
                        string log = Path.ChangeExtension(config, ".log");
                        if (File.Exists(log)) { string text = File.ReadAllText(log); Check(!text.Contains("IMG_") && !text.Contains("Recording"), "no file names in the log"); }
                    }
                }
            }
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string type, string title);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out int process);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr window, StringBuilder text, int max);
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr window, int[] rect);
        [DllImport("user32.dll")] private static extern bool PrintWindow(IntPtr window, IntPtr dc, uint flags);

        private static string TitleOf(IntPtr window) { var t = new StringBuilder(200); GetWindowText(window, t, 200); return t.ToString(); }

        /// <summary>The app was started with --tray, so its only visible window is the dialog.</summary>
        private static IntPtr Dialog(Process p)
        {
            int owner;
            for (IntPtr w = IntPtr.Zero; (w = FindWindowEx(IntPtr.Zero, w, null, null)) != IntPtr.Zero;)
                if (IsWindowVisible(w) && GetWindowThreadProcessId(w, out owner) != 0 && owner == p.Id && TitleOf(w).EndsWith("DoubleScreen")) return w;
            return IntPtr.Zero;
        }

        private static void Shoot(IntPtr window, string path)
        {
            var r = new int[4];
            GetWindowRect(window, r);
            using (var b = new System.Drawing.Bitmap(r[2] - r[0], r[3] - r[1]))
            using (var g = System.Drawing.Graphics.FromImage(b))
            {
                IntPtr dc = g.GetHdc();
                PrintWindow(window, dc, 2);
                g.ReleaseHdc(dc);
                b.Save(path);
            }
        }

        private static void PasteCancelTest()
        {
            using (var from = new TempFolder())
            using (var to = new TempFolder())
            using (var pair = new BridgePair { DelayMs = 10 })
            {
                string a = from.File("a.bin", 50000000);
                pair.Other.OfferFiles(new[] { a }, true);
                PumpUntil(() => Clipboard.GetDataObject().GetDataPresent(RemoteFilesObject.MarkerFormat), "files on the clipboard");
                using (Process paste = StartPaste(to.Root))
                {
                    try
                    {
                        PumpUntil(() => pair.Transfer != null && pair.Transfer.BytesDone > 500000, "transfer running");
                        pair.Transfer.Cancel();
                        Thread.Sleep(1500);
                        string[] left = Directory.GetFiles(to.Root);
                        Console.WriteLine("      left behind: " + (left.Length == 0 ? "nothing" : string.Join(", ", left.Select(f => Path.GetFileName(f) + " " + new FileInfo(f).Length))));
                        Check(left.Length == 0, "no partial file");
                    }
                    finally { paste.StandardInput.Close(); if (!paste.WaitForExit(5000)) paste.Kill(); }
                }
                Check(pair.Transfer.State == TransferState.Cancelled && new FileInfo(a).Length == 50000000, "original untouched");
            }
        }

        private static Dictionary<string, string> Snapshot(string root)
        {
            using (var md5 = System.Security.Cryptography.MD5.Create())
                return Directory.GetFileSystemEntries(root, "*", SearchOption.AllDirectories).ToDictionary(p => p.Substring(root.Length + 1), p =>
                    Directory.Exists(p) ? "folder" : BitConverter.ToString(md5.ComputeHash(File.ReadAllBytes(p))) + " " +
                        File.GetLastWriteTimeUtc(p).ToString("s") + " " + (File.GetAttributes(p) & (FileAttributes.Hidden | FileAttributes.ReadOnly)));
        }

        /// <summary>Takes out only what this test put in, recognized by its unique folder name.</summary>
        private static int RemoveFromRecycleBin(string originalFolder)
        {
            int found = 0;
            string bin = Path.Combine(Path.GetPathRoot(originalFolder), "$Recycle.Bin", System.Security.Principal.WindowsIdentity.GetCurrent().User.Value);
            foreach (string info in Directory.GetFiles(bin, "$I*"))
            {
                if (!Encoding.Unicode.GetString(File.ReadAllBytes(info)).Contains(Path.GetFileName(originalFolder))) continue;
                string content = Path.Combine(bin, "$R" + Path.GetFileName(info).Substring(2));
                if (Directory.Exists(content)) Directory.Delete(content, true); else File.Delete(content);
                File.Delete(info);
                found++;
            }
            return found;
        }
    }
}
