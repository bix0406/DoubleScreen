using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using DoubleScreen.Core;
using DoubleScreen.Helper;
using DoubleScreen.Input;

namespace DoubleScreen.Tests
{
    /// <summary>
    /// Run without arguments for the safe tests, or with --only TEXT for those with that text in the name. --paste uses the real clipboard. --lan listens on all addresses, so Windows Firewall may ask about it. With --live it instead drives the real mouse and keyboard hooks,
    /// which takes over this PC's pointer for a few seconds.
    /// </summary>
    internal static partial class Program
    {
        private const string Code = "ABCDE-FGHJK-LMNPQ-RSTUV";
        private static int _failed, _passed;
        private static string _only; // part of a test name

        private static int Main(string[] args)
        {
            if (args.Length == 2 && args[0] == "--paste-into") return PasteInto(args[1]);
            int only = Array.IndexOf(args, "--only");
            if (only >= 0 && only + 1 < args.Length) _only = args[only + 1];
            if (args.Contains("--problems")) Run("Problems are explained", ProblemTest);
            else if (args.Contains("--lan")) Run("Waiting app accepts every address of the PC", AnyAddressTest);
            else if (args.Contains("--paste")) return PasteMain();
            else if (args.Contains("--live"))
            {
                if (!WaitForIdle())
                {
                    Console.WriteLine("SKIPPED: someone is using the mouse or keyboard. Run again with hands off.");
                    return 2;
                }
                Log.FilePath = Path.Combine(Path.GetTempPath(), "DoubleScreen.Tests.log");
                File.Delete(Log.FilePath);
                Run("Live: injected pointer lands on the exact pixel", LivePointerTest);
                Run("Live: injected keys reach Windows and are released", LiveKeyTest);
                Run("Live: both Shift keys hold for other keys, as in Shift+Del", LiveShiftTest);
                using (var hand = new HandWatcher())
                {
                    Run("Live: hooks hand control over and back", LiveControlTest);
                    Run("Live: pointer comes back at the edge while still moving", LiveReturnTest);
                    if (hand.Moves > 0) Console.WriteLine("DISTURBED: the mouse was moved by hand " + hand.Moves + " times, so a failure above may not count. Run again.");
                }
                if (_failed > 0) Console.WriteLine(File.ReadAllText(Log.FilePath));
            }
            else
            {
                // Independent and mostly waiting on timeouts, so they run side by side.
                Task.WaitAll(
                    Start("Layout: edges, gaps and entry points", LayoutTest),
                    Start("Messages survive encoding; garbage is rejected", MessageTest),
                    Start("Channel: round trip, wrong code, tampering", ChannelTest),
                    Start("Helper: input is routed to it only when needed", HelperRoutingTest),
                    Start("Helper: refuses everything but VMware and the password screen", HelperGuardTest),
                    Start("Helper: captured VMware pointer gets motion", CapturedPointerTest),
                    Start("Helper: follows Windows to another desktop", DesktopTest),
                    Start("Controlled PC stays awake", KeepAwakeTest),
                    Start("Win+L: locks the controlled PC", LockInjectorTest),
                    Start("Win+L: this PC is spared only while Win is held", LockKeyGuardTest),
                    Start("Win+L: the Windows policy is put back as it was", LockKeyPolicyTest),
                    Start("Helper: pipe, lost app, lost helper", HelperPipeTest),
                    Start("Clipboard: text and files arrive complete", ClipTransferTest),
                    Start("Clipboard: cut removes originals only when safe", ClipCutTest),
                    Start("Clipboard: changed file, cancel, lost connection", ClipFailureTest),
                    Start("Clipboard: unsafe names and requests are refused", ClipRefusalTest),
                    Start("Clipboard: newest copy wins after reconnecting", ClipNewestTest),
                    Start("Clipboard: input stays quick during a transfer", ClipPriorityTest),
                    Start("Settings: code is stored encrypted", SettingsTest),
                    Start("Injector: nothing stays held", InjectorTest),
                    Start("Slow, indirect connection: keyboard PC connects", () => RelayedTest(false)),
                    Start("Slow, indirect connection: controlled PC connects", () => RelayedTest(true)),
                    Start("Address answers, waiting app is off", DeadTargetTest),
                    Start("Waiting app shows connections that fail", FailedArrivalTest),
                    Start("Problems are explained: wrong code, same role, busy port", ProblemTest));
            }
            Console.WriteLine("{0} passed, {1} failed", _passed, _failed);
            return _failed == 0 ? 0 : 1;
        }

        private static void Run(string name, Action test)
        {
            if (_only != null && name.IndexOf(_only, StringComparison.OrdinalIgnoreCase) < 0) return;
            try { test(); Interlocked.Increment(ref _passed); Console.WriteLine("PASS  " + name); }
            catch (Exception ex) { Interlocked.Increment(ref _failed); Console.WriteLine("FAIL  " + name + "\n      " + ex); }
        }

        private static Task Start(string name, Action test)
        {
            return Task.Factory.StartNew(() => Run(name, test), TaskCreationOptions.LongRunning);
        }

        private static void Check(bool ok, string what) { if (!ok) throw new Exception("Expected: " + what); }

        private static void Eventually(Func<bool> condition, string what, int ms = 5000)
        {
            int start = Environment.TickCount;
            while (!condition())
            {
                if (Environment.TickCount - start > ms) throw new Exception("Timed out waiting for: " + what);
                Thread.Sleep(5);
            }
        }

        private static void LayoutTest()
        {
            // A tall screen beside a short one, offset down: there is a gap above the right one.
            var l = new ScreenLayout(new[] { new RectI(0, 0, 1920, 1080), new RectI(1920, 400, 3200, 1120) });
            Check(l.Bounds.Right == 3200 && l.Bounds.Bottom == 1120, "bounds cover both");
            Check(l.IsPast(Side.Right, 3200, 500) && !l.IsPast(Side.Right, 3199, 500), "right edge");
            Check(l.IsPast(Side.Left, -1, 5) && !l.IsPast(Side.Left, 0, 5), "left edge");
            PointI p = l.EntryPoint(Side.Right, 0);
            Check(p.X == 3195 && p.Y == 400, "entry skips the gap, got " + p);
            p = l.Clamp(2500, 100);
            Check(l.Monitors.Any(m => m.Contains(p.X, p.Y)), "clamp lands on a monitor");
            Check(l.EntryPoint(Side.Left, 0.5).X == 4, "left entry");
            Check(Math.Abs(l.FractionAlong(Side.Left, 0, 1119) - 1) < 1e-9, "fraction reaches 1");
        }

        private static void MessageTest()
        {
            var layout = new ScreenLayout(new[] { new RectI(0, 0, 100, 50), new RectI(-80, 0, 0, 50) });
            Message h = Message.Decode(Message.Hello(Role.Controlled, "B\u00FCro", layout).Encode());
            Check(h.Role == Role.Controlled && h.Name == "B\u00FCro" && h.Layout.Bounds.Left == -80, "hello");
            Message k = Message.Decode(Message.Key(65, 30, KeyFlags.Up | KeyFlags.Extended).Encode());
            Check(k.A == 65 && k.B == 30 && k.C == 3, "key");
            var random = new Random(1);
            for (int i = 0; i < 20000; i++)
            {
                var junk = new byte[random.Next(0, 60)];
                random.NextBytes(junk);
                if (junk.Length > 0) junk[0] = (byte)random.Next(0, 17);
                try { Message.Decode(junk); }
                catch (InvalidDataException) { }
            }
        }

        private static void Pair(out TcpClient a, out TcpClient b)
        {
            var l = new TcpListener(IPAddress.Loopback, 0);
            l.Start();
            a = new TcpClient();
            a.Connect(IPAddress.Loopback, ((IPEndPoint)l.LocalEndpoint).Port);
            b = l.AcceptTcpClient();
            l.Stop();
            a.ReceiveTimeout = b.ReceiveTimeout = 3000;
        }

        private static void ChannelTest()
        {
            byte[] key = SecureChannel.DeriveMasterKey(Code), wrong = SecureChannel.DeriveMasterKey(Code + "X");
            Check(key.SequenceEqual(SecureChannel.DeriveMasterKey(" abcde fghjk lmnpq rstuv ")), "code ignores case and spacing");
            foreach (byte[] otherKey in new[] { key, wrong })
            {
                TcpClient a, b;
                Pair(out a, out b);
                var server = Task.Run(() => SecureChannel.Handshake(b.GetStream(), otherKey, true));
                SecureChannel ca = SecureChannel.Handshake(a.GetStream(), key, false), cb = server.Result;
                if (otherKey == wrong)
                {
                    byte[] f = ca.Seal(new byte[] { 1 });
                    a.GetStream().Write(f, 0, f.Length);
                    try { cb.Read(); throw new Exception("Wrong code was accepted"); }
                    catch (PairingException) { }
                }
                else
                {
                    for (int n = 1; n < 400; n += 7)
                    {
                        byte[] data = Enumerable.Range(0, n).Select(i => (byte)i).ToArray();
                        byte[] f = ca.Seal(data);
                        if (n > 30) Check(!Contains(f, data.Take(16).ToArray()), "ciphertext hides the payload");
                        a.GetStream().Write(f, 0, f.Length);
                        Check(cb.Read().SequenceEqual(data), "payload of " + n);
                    }
                    byte[] bad = ca.Seal(new byte[] { 1, 2, 3 });
                    bad[3] ^= 1;
                    a.GetStream().Write(bad, 0, bad.Length);
                    try { cb.Read(); throw new Exception("Tampered frame was accepted"); }
                    catch (InvalidDataException) { }
                }
                a.Close(); b.Close();
            }
            Check(SecureChannel.NormalizeCode(SecureChannel.GenerateCode()).Length == 20, "generated code length");
        }

        private static bool Contains(byte[] haystack, byte[] needle)
        {
            for (int i = 0; i + needle.Length <= haystack.Length; i++)
                if (haystack.Skip(i).Take(needle.Length).SequenceEqual(needle)) return true;
            return false;
        }

        private static void SettingsTest()
        {
            string path = Path.GetTempFileName();
            try
            {
                new AppSettings { Code = Code, Host = "10.0.0.5", OtherScreen = Side.Top, PointerSpeed = 1.5 }.Save(path);
                Check(!File.ReadAllText(path).Contains("FGHJK"), "code is not stored in clear");
                AppSettings s = AppSettings.Load(path);
                Check(s.Code == Code && s.Host == "10.0.0.5" && s.OtherScreen == Side.Top && s.PointerSpeed == 1.5, "settings reload");
                Check(s.Problem() == null, "settings are complete");
                Check(s.KeepAwake, "the controlled PC is kept awake unless turned off");
                Check(new AppSettings().Problem() != null, "blank settings are incomplete");
                foreach (string code in new[] { "7", "--", "p\u00E4ss w\u00F6rd!", new string('x', 5000) })
                {
                    new AppSettings { Code = code, Host = "h" }.Save(path);
                    s = AppSettings.Load(path);
                    Check(s.Code == code && s.Problem() == null, "any code length is accepted: " + code.Length);
                }
                Check(new AppSettings { Code = " ", Host = "h" }.Problem() != null, "an empty code is refused");
                Check(Hotkey.Parse("Ctrl+Shift+F12").ToString() == "Ctrl+Shift+F12" && Hotkey.Parse("Ctrl+Nope") == null, "hotkey text");
            }
            finally { File.Delete(path); }
        }

        private static void InjectorTest()
        {
            var sink = new RecordingSink();
            var inj = new Injector(sink);
            inj.Handle(Message.Key(65, 30, KeyFlags.None));
            Check(sink.Count == 0, "input before Enter is ignored");
            inj.Handle(Message.Enter(new PointI(5, 6)));
            inj.Handle(Message.Key(0xA2, 29, KeyFlags.None));
            inj.Handle(Message.Button(0, true));
            inj.Handle(Message.Button(99, true));
            inj.Handle(Message.Leave());
            Check(sink.Has("key A2 up") && sink.Has("button 0 up") && !sink.Has("button 99 down"), "held input released");
        }

        private static void LockInjectorTest()
        {
            const int Win = 0x5B, L = 0x4C;
            var sink = new RecordingSink();
            int locked = 0;
            var inj = new Injector(sink, () => { Check(sink.Has("key 5B up"), "Win is released before locking"); locked++; });
            Action<int, bool> key = (vk, down) => inj.Handle(Message.Key(vk, vk == L ? 38 : vk, (vk == Win ? KeyFlags.Extended : 0) | (down ? 0 : KeyFlags.Up)));
            inj.Handle(Message.Enter(new PointI(1, 1)));

            key(L, true); key(L, false);
            Check(locked == 0 && sink.Has("key 4C down"), "L alone is just typed");
            sink.Clear();
            key(Win, true); key(L, true); key(L, true); key(L, true); key(L, false); key(Win, false);
            Check(locked == 1 && !sink.Has("key 4C down") && !sink.Has("key 4C up"), "Win+L locks once and types nothing, locked " + locked);
            Check(sink.Has("key E8 down"), "Start menu stays closed");
            key(L, true); key(L, false);
            Check(locked == 1 && sink.Has("key 4C down"), "L can be typed in the password afterwards");

            foreach (int modifier in new[] { 0xA0, 0xA2, 0xA4 })
            {
                key(modifier, true); key(Win, true); key(L, true); key(L, false); key(Win, false); key(modifier, false);
                Check(locked == 1, "other shortcuts with Win and L do not lock");
            }
            key(Win, true); key(L, true);
            inj.Handle(Message.Leave());
            inj.Handle(Message.Enter(new PointI(1, 1)));
            sink.Clear();
            key(L, true);
            Check(locked == 2 && sink.Has("key 4C down"), "leaving with the keys down leaves nothing behind");
        }

        private static void LockKeyGuardTest()
        {
            string name = "DoubleScreen.Test." + Guid.NewGuid().ToString("N");
            var asked = new List<bool>();
            Func<bool?> last = () => { lock (asked) return asked.Count == 0 ? (bool?)null : asked[asked.Count - 1]; };
            using (var server = new HelperServer(name, null, new RecordingSink(), () => new PointI(1, 1), h => { lock (asked) asked.Add(h); }, () => true))
            {
                new Thread(server.Run) { IsBackground = true }.Start();
                using (var client = new HelperClient(name, () => true, false))
                {
                    Eventually(() => client.Available, "connect", 10000);
                    using (var guard = new LockKeyGuard(client.Send, () => "test"))
                    {
                        Thread.Sleep(100);
                        Check(last() == null, "nothing happens before the Win key is used");
                        guard.Hold(true);
                        Eventually(() => last() == true, "held");
                        Thread.Sleep(1500);
                        Check(last() == true && asked.Count >= 2, "renewed while held");
                        guard.Hold(false);
                        Thread.Sleep(100);
                        Check(last() == true, "kept a moment, as Windows may be late");
                        Eventually(() => last() == false, "let go");
                        guard.Hold(true);
                        Eventually(() => last() == true, "held again");
                    }
                    Check(last() == false, "let go when the app is paused");
                    Check(client.Send(Message.LockKey(true)) && last() == true, "held without a guard");
                    Eventually(() => last() == false, "ends by itself when it is not renewed", 7000);
                    client.Send(Message.LockKey(true));
                }
                Eventually(() => last() == false, "let go when the app is gone");
            }
        }

        /// <summary>In a registry key of its own, so this PC's own lock setting is never touched.</summary>
        private static void LockKeyPolicyTest()
        {
            string path = @"Software\DoubleScreen.Test-" + Guid.NewGuid().ToString("N");
            try
            {
                using (var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(path))
                {
                    Func<string> state = () => (key.GetValue(LockKeyPolicy.Value) ?? "none") + "/" + key.ValueCount;
                    foreach (int? before in new int?[] { null, 0, 1 })
                    {
                        if (before != null) key.SetValue(LockKeyPolicy.Value, before.Value);
                        string start = state();
                        LockKeyPolicy.Set(key, false);
                        Check(state() == start, "nothing to put back, nothing changed: " + state());
                        LockKeyPolicy.Set(key, true); LockKeyPolicy.Set(key, true);
                        Check((int)key.GetValue(LockKeyPolicy.Value) == 1, "locking is held back");
                        LockKeyPolicy.Set(key, false);
                        Check(state() == start, "put back as it was: " + start + ", got " + state());
                    }
                }
            }
            finally { Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(path, false); }
        }

        private static void HelperRoutingTest()
        {
            var direct = new RecordingSink();
            var probe = new FakeProbe();
            var helped = new List<MessageType>();
            bool available = true;
            var blocked = new List<bool>();
            var sink = new HelperRouteSink(direct, probe, m => { if (available) helped.Add(m.Type); return available; }, password => blocked.Add(password));

            sink.Move(new PointI(10, 10)); sink.Key(65, 30, KeyFlags.None); sink.Button(0, true);
            Check(helped.Count == 0 && direct.Count == 3, "other programs never involve the helper");

            probe.Vmware = new RectI(100, 100, 200, 200);
            sink.Move(new PointI(150, 150));
            Check(helped.Count == 1, "moving onto a VM uses the helper");
            probe.Cursor = new PointI(150, 150);
            sink.Button(0, true); sink.Wheel(120, false); sink.Move(new PointI(50, 50));
            Check(helped.Count == 4, "clicking, scrolling and moving off a VM use the helper");
            probe.Cursor = new PointI(50, 50);
            sink.Key(65, 30, KeyFlags.None);
            Check(helped.Count == 4 && direct.Count == 4, "keys go to the program in front, not the one under the pointer");
            probe.InFront = true;
            sink.Key(65, 30, KeyFlags.None); sink.Key(65, 30, KeyFlags.Up);
            Check(helped.Count == 6, "keys for a VM use the helper");

            probe.InFront = false;
            probe.AtPasswordScreen = true;
            sink.Move(new PointI(50, 50)); sink.Button(0, true); sink.Wheel(120, false); sink.Key(65, 30, KeyFlags.None); sink.Key(65, 30, KeyFlags.Up);
            Check(helped.Count == 11 && direct.Count == 4, "everything for the password screen uses the helper");
            probe.AtPasswordScreen = false;
            sink.Key(65, 30, KeyFlags.None);
            Check(helped.Count == 11 && direct.Count == 5, "and nothing any more once it is gone");
            probe.AtPasswordScreen = true;

            available = false;
            int before = direct.Count;
            sink.Key(65, 30, KeyFlags.Up);
            Check(direct.Count == before + 1, "without the helper input is still tried directly");
            sink.Key(65, 30, KeyFlags.Up);
            Check(blocked.SequenceEqual(new[] { true }), "told once that the password screen is blocked");
            sink.Restart();
            sink.Key(65, 30, KeyFlags.Up);
            Check(blocked.Count == 2, "told again the next time");
        }

        private static void HelperGuardTest()
        {
            var real = new RecordingSink();
            var probe = new FakeProbe { Cursor = new PointI(5, 5) };
            var sink = new HelperGuardSink(real, probe, () => false, (x, y) => { });
            sink.Key(65, 30, KeyFlags.None); sink.Button(0, true); sink.Wheel(120, false);
            Check(real.Count == 0, "keys, clicks and scrolling outside VMware are refused");
            sink.Key(65, 30, KeyFlags.Up); sink.Button(0, false);
            Check(real.Count == 2, "releases always pass");
            probe.InFront = true;
            sink.Button(0, true);
            Check(!real.Has("button 0 down"), "a click elsewhere is refused even while VMware is in front");
            sink.Key(65, 30, KeyFlags.None);
            probe.Vmware = new RectI(0, 0, 10, 10);
            sink.Button(0, true);
            Check(real.Has("key 41 down") && real.Has("button 0 down"), "VMware gets its input");

            real = new RecordingSink();
            sink = new HelperGuardSink(real, new FakeProbe { AtPasswordScreen = true }, () => false, (x, y) => { });
            sink.Move(new PointI(3, 4)); sink.Button(0, true); sink.Wheel(120, false); sink.Key(65, 30, KeyFlags.None);
            Check(real.Count == 4, "the password screen gets its input");
        }

        /// <summary>With a desktop that is never shown, as showing another one would interrupt whoever uses the PC.</summary>
        private static void DesktopTest()
        {
            Check(InputDesktop.LockState() == 0 || InputDesktop.LockState() == 1, "Windows tells whether the PC is locked");
            if (InputDesktop.IsElsewhere) { Console.WriteLine("SKIPPED: the PC is locked."); return; }
            string shown = InputDesktop.Current;
            IntPtr other = CreateDesktop("DoubleScreen.Test", null, IntPtr.Zero, 0, 0x10000000, IntPtr.Zero);
            Check(other != IntPtr.Zero && SetThreadDesktop(other), "thread moved to another desktop");
            Check(InputDesktop.IsElsewhere && InputDesktop.Current == "DoubleScreen.Test", "being on the wrong desktop is noticed");
            string problem = InputDesktop.Join();
            Check(problem == null && !InputDesktop.IsElsewhere && InputDesktop.Current == shown, "thread follows to the showing desktop, got " + problem);
            Check(InputDesktop.Join() == null && !InputDesktop.IsPasswordScreen, "a normal desktop is not the password screen");
            CloseDesktop(other);
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateDesktop(string name, string device, IntPtr mode, int flags, uint access, IntPtr security);
        [DllImport("user32.dll")]
        private static extern bool SetThreadDesktop(IntPtr desktop);
        [DllImport("user32.dll")]
        private static extern bool CloseDesktop(IntPtr desktop);
        [DllImport("powrprof.dll")]
        private static extern int CallNtPowerInformation(int level, IntPtr input, int inputSize, out uint output, int outputSize);

        private static uint AwakeFlags()
        {
            const int SystemExecutionState = 16;
            uint flags;
            Check(CallNtPowerInformation(SystemExecutionState, IntPtr.Zero, 0, out flags, 4) == 0, "power state");
            return flags;
        }

        private static void KeepAwakeTest()
        {
            const uint System = 1, Display = 2;
            uint before = AwakeFlags(); // other programs may be keeping it awake as well
            using (var awake = new KeepAwake())
            {
                Check((AwakeFlags() & System) != 0, "PC is kept awake");
                Check((AwakeFlags() & Display) == (before & Display), "screen may turn off");
                awake.KeepScreenOn(true);
                Check((AwakeFlags() & Display) != 0, "screen stays on while controlled");
                awake.KeepScreenOn(false);
                Check((AwakeFlags() & Display) == (before & Display), "screen may turn off again");
            }
            Check(AwakeFlags() == before, "PC may sleep again, flags were " + before + ", now " + AwakeFlags());
        }

        private static void CapturedPointerTest()
        {
            var real = new RecordingSink();
            var probe = new FakeProbe { InFront = true };
            bool hidden = false;
            var motion = new List<string>();
            var sink = new HelperGuardSink(real, probe, () => hidden, (x, y) => motion.Add(x + "," + y));
            sink.Move(new PointI(100, 100)); probe.Cursor = new PointI(100, 100);
            hidden = true;
            sink.Move(new PointI(110, 100)); probe.Cursor = new PointI(110, 100);
            Check(motion.Count == 0 && real.LastMove == "move 110,100", "a merely hidden cursor still gets positions");
            probe.Cursor = new PointI(400, 300); // VMware put it back in the middle
            sink.Move(new PointI(115, 97));
            sink.Move(new PointI(120, 97));
            Check(string.Join(" ", motion) == "5,-3 5,0", "captured pointer gets motion, got " + string.Join(" ", motion));
            hidden = false;
            sink.Move(new PointI(130, 97));
            Check(real.LastMove == "move 130,97", "positions resume after release");
        }

        private static void HelperPipeTest()
        {
            string name = "DoubleScreen.Test." + Guid.NewGuid().ToString("N");
            Func<HelperServer, Thread> run = s => { var t = new Thread(s.Run) { IsBackground = true }; t.Start(); return t; };
            var sink = new RecordingSink();
            bool access = true;
            var server = new HelperServer(name, null, sink, () => new PointI(1, 1), h => { }, () => access);
            Thread thread = run(server);
            using (var client = new HelperClient(name, () => true, false))
            {
                Eventually(() => client.Available, "connect", 10000);
                int start = Environment.TickCount;
                for (int i = 0; i < 1000; i++) Check(client.Send(Message.Move(new PointI(i, 7))), "move " + i);
                int took = Environment.TickCount - start;
                Check(sink.Has("move 999,7"), "the reply comes after the injection");
                Check(took < 5000, "1000 messages are quick, took " + took + " ms");
                access = false;
                Check(!client.Send(Message.Move(new PointI(2, 2))) && client.Available, "refused by Windows, but still connected");
                access = true;
                Check(client.Send(Message.Move(new PointI(3, 3))), "works again");
                client.Send(Message.Key(0xA4, 56, KeyFlags.None));
                client.Send(Message.Leave());
                Check(!sink.Has("key A4 up"), "only input messages are accepted");
            }
            Eventually(() => sink.Has("key A4 up"), "held key released when the app goes away");

            using (var client = new HelperClient(name, () => true, false))
            {
                Eventually(() => client.Available, "reconnect", 10000);
                server.Dispose();
                Check(thread.Join(5000), "helper stops");
                Check(!client.Send(Message.Move(new PointI(1, 1))) && !client.Available, "a lost helper is noticed");
                using (var again = new HelperServer(name, null, sink, () => new PointI(1, 1), h => { }, () => true))
                {
                    run(again);
                    Eventually(() => client.Available, "connects to a restarted helper", 10000);
                }
            }
            using (var impostor = new HelperServer(name, null, sink, () => new PointI(1, 1), h => { }, () => true))
            using (var client = new HelperClient(name, () => true, true))
            {
                run(impostor);
                Thread.Sleep(3000);
                Check(!client.Available, "a pipe of a normal program is not trusted");
            }
            // The real helper cannot run here, but Windows' own System services show what its pipe looks like to a normal program.
            using (var pipe = new System.IO.Pipes.NamedPipeClientStream(".", "ntsvcs", System.IO.Pipes.PipeDirection.InOut,
                System.IO.Pipes.PipeOptions.Asynchronous, System.Security.Principal.TokenImpersonationLevel.Identification))
            {
                pipe.Connect(2000);
                Check(HelperClient.IsMadeBySystem(pipe), "a pipe made by a System service is trusted");
            }
        }

        private static AppSettings Settings(Role role, bool listen, int port, string code = Code)
        {
            return new AppSettings { Role = role, Listen = listen, Host = "127.0.0.1", Port = port, Code = code };
        }

        private static Link MakeController(bool listen, int port, string host = "127.0.0.1")
        {
            return new Link(new LinkOptions
            {
                Role = Role.Controller, Listen = listen, LoopbackOnly = true, Host = host, Port = port, Name = "KeyboardPC",
                PairingCode = Code,
                Screens = () => new ScreenLayout(new[] { new RectI(0, 0, 800, 600) })
            });
        }

        private static void RelayedTest(bool controlledConnects)
        {
            int target = FreePort();
            var sink = new RecordingSink();
            // The two apps reach each other through three relays, each slow to connect.
            using (var last = new Relay(target, 1000))
            using (var relay = new Relay(last.Port, 1000))
            using (var first = new Relay(relay.Port, 1000))
            using (var controlled = new Engine(sink))
            using (Link controller = MakeController(controlledConnects, controlledConnects ? target : first.Port))
            {
                Session session = null;
                int lost = 0;
                controller.Connected += s => session = s;
                controller.Disconnected += (s, r) => { session = null; lost++; };
                controlled.Start(Settings(Role.Controlled, !controlledConnects, controlledConnects ? first.Port : target));
                controller.Start();
                Eventually(() => session != null && controlled.Status.State == LinkState.Connected, "first connection", 15000);

                controller.Send(Message.Enter(new PointI(10, 20)));
                controller.Send(Message.Key(65, 30, KeyFlags.None));
                controller.Send(Message.Key(65, 30, KeyFlags.Up));
                controller.Send(Message.Key(0xA0, 42, KeyFlags.None));
                for (int i = 0; i < 2000; i++) controller.Send(Message.Move(new PointI(i, i)));
                Eventually(() => sink.Has("move 1999,1999"), "last pointer position");
                Check(sink.Has("move 10,20") && sink.Has("key 41 down") && sink.Has("key 41 up"), "input arrives");
                Check(controlled.Status.State == LinkState.InControl, "status shows control");
                Eventually(() => session.LatencyMs >= 0, "latency measured");

                Thread.Sleep(5000); // longer than the silence timeout: pings must keep an idle link open
                Check(lost == 0, "idle link stays up");

                relay.CutAll();
                Eventually(() => sink.Has("key A0 up"), "held Shift released after the link dropped");
                Eventually(() => session != null && controlled.Status.State == LinkState.Connected, "automatic reconnect", 15000);

                relay.Freeze = true; // cable pulled: no reset, just silence
                Eventually(() => lost >= 2, "silent link noticed", 7000);
                relay.CutAll();
                relay.Freeze = false;
                Eventually(() => session != null && controlled.Status.State == LinkState.Connected, "reconnect after silence", 15000);
            }
        }

        private static void DeadTargetTest()
        {
            using (var last = new Relay(FreePort()))
            using (var relay = new Relay(last.Port))
            using (var e = new Engine(new RecordingSink()))
            {
                e.Start(Settings(Role.Controlled, false, relay.Port));
                Eventually(() => e.Status.State == LinkState.Problem && e.Status.Text.Contains("The waiting app did not answer"), "clear message", 15000);
            }
        }

        private static void FailedArrivalTest()
        {
            int port = FreePort();
            using (var e = new Engine(new RecordingSink()))
            {
                e.Start(Settings(Role.Controlled, true, port));
                Eventually(() => e.Status.Text.Contains("on port " + port), "waiting", 15000);
                new TcpClient("127.0.0.1", port).Close();
                Eventually(() => e.Status.State == LinkState.Waiting && e.Status.Text.Contains("connection from 127.0.0.1"), "arrival shown");
            }
        }

        /// <summary>The connection can come from this PC or any other, so every address must be accepted.</summary>
        private static void AnyAddressTest()
        {
            int port = FreePort();
            var options = new LinkOptions
            {
                Role = Role.Controlled, Listen = true, Port = port, Name = "Waiting", PairingCode = Code, Screens = Native.GetScreens
            };
            var addresses = Dns.GetHostAddresses(Dns.GetHostName()).Where(a => a.AddressFamily == AddressFamily.InterNetwork)
                .Concat(new[] { IPAddress.Loopback }).ToList();
            using (var end = new Link(options))
            {
                bool waiting = false;
                end.Progress += (t, bad) => waiting = !bad;
                end.Start();
                Eventually(() => waiting, "waiting", 15000);
                foreach (IPAddress a in addresses)
                {
                    using (Link start = MakeController(false, port, a.ToString()))
                    {
                        bool up = false;
                        start.Connected += s => up = true;
                        start.Start();
                        Eventually(() => up, "connection to address " + addresses.IndexOf(a), 15000);
                    }
                }
                Console.WriteLine("      addresses tried: " + addresses.Count);
            }
        }

        private static void ProblemTest()
        {
            int port = FreePort();
            using (var a = new Engine(new RecordingSink()))
            using (var b = new Engine(new RecordingSink()))
            {
                int t0 = Environment.TickCount;
                Action<Func<bool>, string> expect = (ok, what) =>
                {
                    // Each start derives a key, which is slow on a busy PC.
                    try { Eventually(ok, what, 15000); }
                    catch (Exception) { throw new Exception(what + "; waiting side: \"" + a.Status.Text + "\", connecting side: \"" + b.Status.Text + "\""); }
                    Console.WriteLine("      " + (Environment.TickCount - t0) + " ms: " + what);
                    t0 = Environment.TickCount;
                };
                a.Start(Settings(Role.Controlled, true, port));
                b.Start(Settings(Role.Controlled, false, port));
                expect(() => a.Status.Text.Contains("Both PCs") && b.Status.Text.Contains("Both PCs"), "same role reported on both");
                b.Start(Settings(Role.Controlled, false, port, "ANOTHER-CODE-ALTOGETHER"));
                expect(() => a.Status.Text.Contains("do not match") && b.Status.Text.Contains("do not match"), "wrong code reported on both");
                b.Start(Settings(Role.Controlled, true, port));
                expect(() => b.Status.Text.Contains("already used"), "busy port reported");
                a.Start(Settings(Role.Controlled, true, port, "7"));
                b.Start(Settings(Role.Controlled, false, port, "8"));
                expect(() => a.Status.Text.Contains("do not match"), "one-character codes are still compared");
                b.Start(Settings(Role.Controlled, false, port, "7"));
                expect(() => a.Status.Text.Contains("Both PCs"), "matching one-character code is accepted");
            }
        }

        // ---- Live tests -------------------------------------------------------------------------------------

        [DllImport("user32.dll")] private static extern void mouse_event(uint flags, int x, int y, int data, IntPtr extra);
        [DllImport("user32.dll")] private static extern void keybd_event(byte vk, byte scan, uint flags, IntPtr extra);
        [DllImport("user32.dll")] private static extern uint MapVirtualKey(uint code, uint type);

        private static PointI Cursor() { Native.POINT p; Native.GetCursorPos(out p); return new PointI(p.X, p.Y); }
        private static void Nudge(int dx, int dy) { mouse_event(1, dx, dy, 0, IntPtr.Zero); Thread.Sleep(15); }
        private static void Press(int vk, bool down)
        {
            keybd_event((byte)vk, (byte)MapVirtualKey((uint)vk, 0), down ? 0u : 2u, IntPtr.Zero);
            Thread.Sleep(20);
        }

        /// <summary>The live tests share the one real pointer, so wait until nobody has touched it for a while.</summary>
        private static bool WaitForIdle(int tries = 400)
        {
            var info = new Native.LASTINPUTINFO { Size = Marshal.SizeOf(typeof(Native.LASTINPUTINFO)) };
            for (int i = 0; i < tries; i++)
            {
                if (Native.GetLastInputInfo(ref info) && unchecked(Environment.TickCount - info.Time) > 3000) return true;
                Thread.Sleep(100);
            }
            return false;
        }

        private static void LivePointerTest()
        {
            ScreenLayout screens = Native.GetScreens();
            PointI before = Cursor();
            foreach (var p in new[] { new PointI(0, 0), new PointI(1, 1), new PointI(777, 333), new PointI(screens.Monitors[0].Right - 1, screens.Monitors[0].Bottom - 1) })
            {
                Native.MoveCursor(screens, p);
                Thread.Sleep(30);
                PointI c = Cursor();
                Check(c.X == p.X && c.Y == p.Y, "cursor at " + p + ", got " + c);
            }
            Native.MoveCursor(screens, before);
        }

        private static void LiveKeyTest()
        {
            var injector = new Injector(new WindowsInputSink());
            PointI before = Cursor();
            injector.Handle(Message.Enter(before));
            // Left Shift, right Ctrl (an extended key) and F15: scan codes must map to exactly these keys.
            int[][] keys = { new[] { 0xA0, 0x2A, 0 }, new[] { 0xA3, 0x1D, (int)KeyFlags.Extended }, new[] { 0x7E, 0x66, 0 } };
            try
            {
                foreach (int[] k in keys)
                {
                    injector.Handle(Message.Key(k[0], k[1], (KeyFlags)k[2]));
                    Eventually(() => Native.GetAsyncKeyState(k[0]) < 0, "key down " + k[0].ToString("X"), 1000);
                }
            }
            finally { injector.Handle(Message.Leave()); }
            foreach (int[] k in keys) Eventually(() => Native.GetAsyncKeyState(k[0]) >= 0, "key released " + k[0].ToString("X"), 1000);
        }

        private static void LiveControlTest()
        {
            ScreenLayout screens = Native.GetScreens();
            PointI before = Cursor();
            int port = FreePort();
            var sink = new RecordingSink();
            using (var controlled = new Engine(sink))
            using (var controller = new Engine())
            {
                try
                {
                    controlled.Start(Settings(Role.Controlled, true, port));
                    controller.Start(Settings(Role.Controller, false, port));
                    Eventually(() => controller.Status.State == LinkState.Connected && controlled.Status.State == LinkState.Connected, "connected");

                    Native.MoveCursor(screens, new PointI(screens.Bounds.Right - 3, screens.Bounds.Top + 500));
                    Thread.Sleep(50);
                    Check(controller.Status.State == LinkState.Connected, "no switch before the edge");
                    for (int i = 0; i < 5; i++) Nudge(10, 0);
                    Eventually(() => controller.Status.State == LinkState.InControl, "push past the edge switches");
                    Thread.Sleep(200);
                    PointI parked = Cursor();
                    Check(parked.X == screens.Center.X && parked.Y == screens.Center.Y, "cursor parked at the center, got " + parked);

                    string first = sink.LastMove;
                    for (int i = 0; i < 10; i++) Nudge(20, 10);
                    Eventually(() => sink.LastMove != first, "motion is sent");
                    Check(Cursor().X == parked.X && Cursor().Y == parked.Y, "local cursor stays put");

                    Press(0x5B, true);
                    Eventually(() => Native.GetAsyncKeyState(0xA2) < 0, "Win is disguised here by Ctrl");
                    Check(Native.GetAsyncKeyState(0x5B) >= 0, "Win itself stays away from this PC");
                    Press(0x5B, false);
                    Eventually(() => Native.GetAsyncKeyState(0xA2) >= 0, "Ctrl released again");
                    Check(sink.Has("key 5B down") && sink.Has("key 5B up") && !sink.Has("key A2 down"), "only Win is sent");

                    Press(0x7E, true); Press(0x7E, false); // F15: harmless if it leaks
                    Eventually(() => sink.Has("key 7E down") && sink.Has("key 7E up"), "key sent");
                    mouse_event(0x800, 0, 0, -120, IntPtr.Zero);
                    Eventually(() => sink.Has("wheel -120"), "wheel sent");
                    Check(controller.Status.State == LinkState.InControl, "still in control before clicking");
                    mouse_event(0x20, 0, 0, 0, IntPtr.Zero);
                    mouse_event(0x40, 0, 0, 0, IntPtr.Zero);
                    Eventually(() => sink.Has("button 2 down") && sink.Has("button 2 up"), "click sent");

                    for (int i = 0; i < 40 && controller.Status.State == LinkState.InControl; i++) Nudge(-60, 0);
                    Eventually(() => controller.Status.State == LinkState.Connected && controlled.Status.State == LinkState.Connected, "pushing back returns control");
                    Check(Cursor().X > screens.Bounds.Right - 700, "cursor returns near the shared edge, got " + Cursor());

                    sink.Clear();
                    HotkeyPress();
                    Eventually(() => controller.Status.State == LinkState.InControl, "shortcut switches over");
                    Check(!sink.Has("key 7B down"), "shortcut key is not sent");
                    HotkeyPress();
                    Eventually(() => controller.Status.State == LinkState.Connected, "shortcut switches back");
                    foreach (int vk in new[] { 0xA0, 0xA2, 0x7B }) Check(Native.GetAsyncKeyState(vk) >= 0, "no local key stuck: " + vk.ToString("X"));

                    HotkeyPress();
                    Eventually(() => controller.Status.State == LinkState.InControl, "switch over again");
                    controlled.Stop();
                    Eventually(() => controller.Status.State != LinkState.InControl, "losing the other PC returns control");
                    PointI a = Cursor();
                    Nudge(-30, 0);
                    Check(Cursor().X != a.X, "local mouse works again");
                }
                finally { Native.MoveCursor(screens, before); }
            }
        }

        /// <summary>Like a hand that does not stop: events are always on their way when control changes.</summary>
        private static void LiveReturnTest()
        {
            ScreenLayout screens = Native.GetScreens();
            PointI before = Cursor();
            int port = FreePort();
            using (var controlled = new Engine(new RecordingSink()))
            using (var controller = new Engine())
            {
                int step = 0;
                bool stop = false;
                var mover = new Thread(() => { while (!stop) { int s = step; if (s != 0) mouse_event(1, s, 0, 0, IntPtr.Zero); else Thread.Sleep(0); } }) { IsBackground = true };
                try
                {
                    controlled.Start(Settings(Role.Controlled, true, port));
                    controller.Start(Settings(Role.Controller, false, port));
                    Eventually(() => controller.Status.State == LinkState.Connected, "connected");
                    mover.Start();
                    var wrong = new List<string>();
                    for (int round = 0; round < 25; round++)
                    {
                        Native.MoveCursor(screens, new PointI(screens.Bounds.Right - 3, screens.Bounds.Top + 300));
                        step = 3;
                        Eventually(() => controller.Status.State == LinkState.InControl, "over, round " + round);
                        Thread.Sleep(30);
                        step = -3;
                        Eventually(() => controller.Status.State == LinkState.Connected, "back, round " + round);
                        step = 0;
                        Thread.Sleep(20);
                        PointI c = Cursor();
                        if (controller.Status.State == LinkState.InControl) continue; // a hand pushed it over again
                        if (Math.Abs(c.X - screens.Center.X) < 400 && Math.Abs(c.Y - screens.Center.Y) < 50) wrong.Add(c.ToString());
                    }
                    Check(wrong.Count == 0, "never mid-screen, but " + wrong.Count + " of 25 times: " + string.Join("  ", wrong.Take(5)));
                }
                finally { stop = true; Native.MoveCursor(screens, before); }
            }
        }

        /// <summary>Counts mouse movement that no program made.</summary>
        private sealed class HandWatcher : IDisposable
        {
            private const int Injected = 1;
            private readonly Native.HookProc _proc;
            private readonly Thread _thread;
            private System.Windows.Forms.Control _window;
            private readonly ManualResetEvent _ready = new ManualResetEvent(false);
            public int Moves;

            public HandWatcher()
            {
                IntPtr hook = IntPtr.Zero;
                _proc = (code, w, l) =>
                {
                    if (code >= 0 && (Marshal.ReadInt32(l, 12) & Injected) == 0) Moves++; // MSLLHOOKSTRUCT.flags
                    return Native.CallNextHookEx(IntPtr.Zero, code, w, l);
                };
                _thread = new Thread(() =>
                {
                    _window = new System.Windows.Forms.Control();
                    IntPtr unused = _window.Handle;
                    hook = Native.SetWindowsHookEx(Native.WH_MOUSE_LL, _proc, Native.GetModuleHandle(null), 0);
                    // The newest hook is asked first, and the app swallows what it handles, so stay in front.
                    var t = new System.Windows.Forms.Timer { Interval = 300 };
                    t.Tick += (s, e) => { Native.UnhookWindowsHookEx(hook); hook = Native.SetWindowsHookEx(Native.WH_MOUSE_LL, _proc, Native.GetModuleHandle(null), 0); };
                    t.Start();
                    _ready.Set();
                    System.Windows.Forms.Application.Run();
                    Native.UnhookWindowsHookEx(hook);
                }) { IsBackground = true };
                _thread.SetApartmentState(ApartmentState.STA);
                _thread.Start();
                _ready.WaitOne();
            }

            public void Dispose() { _window.BeginInvoke(new Action(System.Windows.Forms.Application.ExitThread)); _thread.Join(2000); }
        }

        /// <summary>
        /// The whole way: key press, hook, link, injection. Uses Home instead of Del, which takes the same path
        /// but does no harm in whatever window has the focus.
        /// </summary>
        private static void LiveShiftTest()
        {
            const uint Extended = 1, Up = 2, ScanCode = 8; // by scan code, like a keyboard does
            int port = FreePort();
            var keys = new KeysOnlySink();
            using (var arrived = new KeyWatcher())
            using (var controlled = new Engine(keys))
            using (var controller = new Engine())
            {
                // What Windows makes of it without the app. Shift and the numpad depend on Num Lock.
                var direct = new Dictionary<int, string>();
                arrived.AppOnly = false;
                foreach (int shift in new[] { 0x2A, 0x36 }) direct[shift] = ShiftNumpad(arrived, shift);
                // The receiving PC by itself must make the same of it.
                var receiver = new WindowsInputSink();
                foreach (int shift in new[] { 0x2A, 0x36 })
                {
                    int vk = shift == 0x2A ? 0xA0 : 0xA1;
                    arrived.Clear();
                    receiver.Key(vk, shift, KeyFlags.None); Thread.Sleep(30);
                    receiver.Key(0x24, 0x47, KeyFlags.None); Thread.Sleep(30);
                    receiver.Key(0x24, 0x47, KeyFlags.Up); Thread.Sleep(30);
                    receiver.Key(vk, shift, KeyFlags.Up); Thread.Sleep(150);
                    Check(arrived.ToString() == direct[shift], "numpad like a real keyboard: " + direct[shift] + ", got " + arrived);
                }
                arrived.AppOnly = true;

                controlled.Start(Settings(Role.Controlled, true, port));
                controller.Start(Settings(Role.Controller, false, port));
                Eventually(() => controller.Status.State == LinkState.Connected && controlled.Status.State == LinkState.Connected, "connected");
                controller.ToggleControl();
                Eventually(() => controlled.Status.State == LinkState.InControl, "in control");
                var wrong = new List<string>();
                foreach (int shift in new[] { 0x2A, 0x36 })
                {
                    // And the sending PC must pass on the four key events, without the ones Windows adds.
                    keys.Sent.Clear();
                    ShiftNumpad(arrived, shift);
                    string sent = string.Join(" ", keys.Sent), scan = shift.ToString("X");
                    // Windows presses Shift again after a numpad key, which is no different from holding it.
                    if (sent != scan + " 47 47up " + scan + "up" && sent != scan + " 47 47up " + scan + " " + scan + "up") wrong.Add("numpad sent as " + sent);
                }
                foreach (int shift in new[] { 0x2A, 0x36 })
                {
                    arrived.Clear();
                    keybd_event(0, (byte)shift, ScanCode, IntPtr.Zero); Thread.Sleep(30);
                    keybd_event(0, 0x47, ScanCode | Extended, IntPtr.Zero); Thread.Sleep(30);
                    keybd_event(0, 0x47, ScanCode | Extended | Up, IntPtr.Zero); Thread.Sleep(30);
                    keybd_event(0, (byte)shift, ScanCode | Up, IntPtr.Zero); Thread.Sleep(150);
                    string got = arrived.ToString(), want = shift == 0x2A ? "A0 down, 24 down with Shift, 24 up with Shift, A0 up" : "A1 down, 24 down with Shift, 24 up with Shift, A1 up";
                    if (got != want) wrong.Add((shift == 0x2A ? "left" : "right") + " Shift gave: " + got);
                }
                Check(wrong.Count == 0, "Shift held while Home arrives; " + string.Join("; ", wrong));
            }
            Check(Native.GetAsyncKeyState(0x10) >= 0, "no Shift stuck");
        }

        private static string ShiftNumpad(KeyWatcher arrived, int shift)
        {
            const uint Up = 2, ScanCode = 8;
            arrived.Clear();
            keybd_event(0, (byte)shift, ScanCode, IntPtr.Zero); Thread.Sleep(30);
            keybd_event(0, 0x47, ScanCode, IntPtr.Zero); Thread.Sleep(30);
            keybd_event(0, 0x47, ScanCode | Up, IntPtr.Zero); Thread.Sleep(30);
            keybd_event(0, (byte)shift, ScanCode | Up, IntPtr.Zero); Thread.Sleep(150);
            return arrived.ToString();
        }

        private sealed class KeysOnlySink : IInputSink
        {
            private readonly WindowsInputSink _windows = new WindowsInputSink();
            public void Move(PointI p) { }
            public void Button(int button, bool down) { }
            public void Wheel(int delta, bool horizontal) { }
            public readonly List<string> Sent = new List<string>();
            public void Key(int vk, int scan, KeyFlags flags)
            {
                Sent.Add(scan.ToString("X") + ((flags & KeyFlags.Up) != 0 ? "up" : ""));
                _windows.Key(vk, scan, flags);
            }
        }

        /// <summary>Records the keys the app injects, and whether Windows considers Shift held at that moment.</summary>
        private sealed class KeyWatcher : IDisposable
        {
            private readonly Native.HookProc _proc;
            private readonly Thread _thread;
            private readonly List<string> _keys = new List<string>();
            public volatile bool AppOnly = true;
            private System.Windows.Forms.Control _window;
            private readonly ManualResetEvent _ready = new ManualResetEvent(false);

            public KeyWatcher()
            {
                _proc = (code, w, l) =>
                {
                    var k = (Native.KBDLLHOOKSTRUCT)Marshal.PtrToStructure(l, typeof(Native.KBDLLHOOKSTRUCT));
                    if (code >= 0 && (k.ExtraInfo == Native.Signature || !AppOnly || k.ScanCode > 0xFF))
                    {
                        bool isShift = k.VkCode == 0x10 || k.VkCode == 0xA0 || k.VkCode == 0xA1;
                        lock (_keys) _keys.Add(k.VkCode.ToString("X") + ((k.Flags & 0x80) != 0 ? " up" : " down") +
                            (!isShift && Native.GetAsyncKeyState(0x10) < 0 ? " with Shift" : ""));
                    }
                    return Native.CallNextHookEx(IntPtr.Zero, code, w, l);
                };
                _thread = new Thread(() =>
                {
                    _window = new System.Windows.Forms.Control();
                    IntPtr unused = _window.Handle;
                    IntPtr hook = Native.SetWindowsHookEx(Native.WH_KEYBOARD_LL, _proc, Native.GetModuleHandle(null), 0);
                    _ready.Set();
                    System.Windows.Forms.Application.Run();
                    Native.UnhookWindowsHookEx(hook);
                }) { IsBackground = true };
                _thread.Start();
                _ready.WaitOne();
            }

            public void Clear() { lock (_keys) _keys.Clear(); }
            public override string ToString() { lock (_keys) return string.Join(", ", _keys); }
            public void Dispose() { _window.BeginInvoke(new Action(System.Windows.Forms.Application.ExitThread)); _thread.Join(2000); }
        }

        private static void HotkeyPress()
        {
            Press(0xA2, true); Press(0xA0, true); Press(0x7B, true);
            Press(0x7B, false); Press(0xA0, false); Press(0xA2, false);
        }

        private static readonly HashSet<int> UsedPorts = new HashSet<int>();

        /// <summary>A port no other test gets, since tests run side by side.</summary>
        internal static int FreePort()
        {
            while (true)
            {
                var l = new TcpListener(IPAddress.Loopback, 0);
                l.Start();
                int port = ((IPEndPoint)l.LocalEndpoint).Port;
                l.Stop();
                lock (UsedPorts) if (UsedPorts.Add(port)) return port;
            }
        }
    }

    internal sealed class FakeProbe : IInputProbe
    {
        public RectI Vmware;
        public bool AtPasswordScreen { get; set; }
        public bool InFront { get; set; }
        public PointI Cursor { get; set; }
        public bool IsAt(PointI p) { return Vmware.Contains(p.X, p.Y); }
    }

    internal sealed class RecordingSink : IInputSink
    {
        private readonly List<string> _events = new List<string>();
        public string LastMove = "";

        private void Add(string e) { lock (_events) _events.Add(e); }
        public bool Has(string e) { lock (_events) return _events.Contains(e); }
        public int Count { get { lock (_events) return _events.Count; } }
        public void Clear() { lock (_events) _events.Clear(); }

        public void Move(PointI p) { LastMove = "move " + p; Add(LastMove); }
        public void Button(int button, bool down) { Add("button " + button + (down ? " down" : " up")); }
        public void Wheel(int delta, bool horizontal) { Add((horizontal ? "hwheel " : "wheel ") + delta); }
        public void Key(int vk, int scan, KeyFlags flags) { Add("key " + vk.ToString("X") + ((flags & KeyFlags.Up) != 0 ? " up" : " down")); }
    }

    /// <summary>Passes a TCP connection on, standing in for the network between the two PCs.</summary>
    internal sealed class Relay : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly List<TcpClient> _clients = new List<TcpClient>();
        private readonly int _target, _dialDelayMs;
        public volatile bool Freeze;
        public readonly int Port;

        public Relay(int target, int dialDelayMs = 0)
        {
            _dialDelayMs = dialDelayMs;
            _target = target;
            Port = Program.FreePort();
            _listener = new TcpListener(IPAddress.Loopback, Port);
            _listener.Start();
            Task.Factory.StartNew(Accept, TaskCreationOptions.LongRunning); // blocking, so not on the shared threads
        }

        private void Accept()
        {
            try
            {
                while (true)
                {
                    TcpClient near = _listener.AcceptTcpClient();
                    var far = new TcpClient();
                    lock (_clients) { _clients.Add(near); _clients.Add(far); }
                    Task.Factory.StartNew(() =>
                    {
                        Thread.Sleep(_dialDelayMs);
                        try { far.Connect(IPAddress.Loopback, _target); }
                        catch (Exception) { near.Close(); return; }
                        new Thread(() => Pump(near, far)) { IsBackground = true }.Start();
                        new Thread(() => Pump(far, near)) { IsBackground = true }.Start();
                    }, TaskCreationOptions.LongRunning);
                }
            }
            catch (SocketException) { }
            catch (ObjectDisposedException) { }
        }

        private void Pump(TcpClient from, TcpClient to)
        {
            try
            {
                var buffer = new byte[4096];
                int n;
                while ((n = from.GetStream().Read(buffer, 0, buffer.Length)) > 0)
                    if (!Freeze) to.GetStream().Write(buffer, 0, n);
            }
            catch (Exception) { }
            if (Freeze) return; // a pulled cable does not announce the disconnect either
            from.Close(); to.Close();
        }

        public void CutAll()
        {
            lock (_clients) { foreach (var c in _clients) c.Close(); _clients.Clear(); }
        }

        public void Dispose() { _listener.Stop(); CutAll(); }
    }
}
