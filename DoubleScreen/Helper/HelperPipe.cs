using System;
using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using DoubleScreen.Core;
using DoubleScreen.Input;

namespace DoubleScreen.Helper
{
    /// <summary>
    /// The helper's end of the pipe. Each request is a length byte and an encoded message; the reply is one byte, sent after
    /// the input was injected, so that input sent directly and through the helper keeps its order.
    /// </summary>
    public sealed class HelperServer : IDisposable
    {
        private const int LockKeyMs = 5000;
        public const byte Done = 1, NoAccess = 2; // the replies

        private readonly string _name;
        private readonly SecurityIdentifier _user;
        private readonly IInputSink _sink;
        private readonly Func<PointI> _cursor;
        private readonly Action<bool> _lockKey;
        private readonly Func<bool> _hasAccess;
        private volatile NamedPipeServerStream _pipe;
        private volatile bool _disposed;

        /// <param name="user">The only account, besides the helper's own, that may connect.</param>
        /// <param name="hasAccess">Tells after each input whether Windows let it through.</param>
        /// <param name="lockKey">Told to keep Win+L from locking this PC (true), and when that is over (false).</param>
        public HelperServer(string name, SecurityIdentifier user, IInputSink sink, Func<PointI> cursor, Action<bool> lockKey, Func<bool> hasAccess)
        {
            _name = name; _user = user; _sink = sink; _cursor = cursor; _lockKey = lockKey; _hasAccess = hasAccess;
        }

        public void Run()
        {
            while (!_disposed)
            {
                try
                {
                    using (var pipe = new NamedPipeServerStream(_name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous, 256, 256, Security()))
                    {
                        _pipe = pipe;
                        if (_disposed) return;
                        pipe.EndWaitForConnection(pipe.BeginWaitForConnection(null, null));
                        Serve(pipe);
                    }
                }
                catch (Exception ex)
                {
                    if (_disposed) return;
                    Log.Write("Helper pipe: " + ex.Message);
                    Thread.Sleep(1000);
                }
            }
        }

        private PipeSecurity Security()
        {
            var s = new PipeSecurity();
            s.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
            using (var me = WindowsIdentity.GetCurrent())
                s.AddAccessRule(new PipeAccessRule(me.User, PipeAccessRights.FullControl, AccessControlType.Allow));
            if (_user != null) s.AddAccessRule(new PipeAccessRule(_user, PipeAccessRights.ReadWrite, AccessControlType.Allow));
            return s;
        }

        private void Serve(Stream pipe)
        {
            var injector = new Injector(_sink);
            injector.Handle(Message.Enter(_cursor()));
            var ack = new byte[1];
            // Ends by itself unless the app keeps asking, so a hanging app cannot leave this PC without its lock key.
            var expiry = new Timer(_ => LockKey(false), null, Timeout.Infinite, Timeout.Infinite);
            try
            {
                while (true)
                {
                    int length = pipe.ReadByte();
                    if (length <= 0) return;
                    var data = new byte[length];
                    for (int got = 0; got < length;)
                    {
                        int n = pipe.Read(data, got, length - got);
                        if (n <= 0) return;
                        got += n;
                    }
                    Message m = Message.Decode(data);
                    if (m.Type == MessageType.Move || m.Type == MessageType.Button || m.Type == MessageType.Wheel || m.Type == MessageType.Key)
                        injector.Handle(m);
                    else if (m.Type == MessageType.LockKey)
                    {
                        expiry.Change(m.A != 0 ? LockKeyMs : Timeout.Infinite, Timeout.Infinite);
                        LockKey(m.A != 0);
                    }
                    ack[0] = m.Type == MessageType.LockKey || _hasAccess() ? Done : NoAccess;
                    pipe.Write(ack, 0, 1);
                }
            }
            catch (InvalidDataException) { }
            catch (IOException) { }
            finally // the app may have died with keys held down
            {
                injector.Reset();
                using (var ended = new ManualResetEvent(false)) if (expiry.Dispose(ended)) ended.WaitOne();
                LockKey(false);
            }
        }

        private void LockKey(bool hold)
        {
            try { _lockKey(hold); }
            catch (Exception ex) { Log.Write("Win+L: " + ex.Message); } // must never end the helper
        }

        public void Dispose()
        {
            _disposed = true;
            var p = _pipe;
            if (p != null) p.Dispose();
        }
    }

    /// <summary>Why input cannot go through the helper. Sent to the other PC, so keep the numbers.</summary>
    public enum HelperProblem { None = 0, Missing = 1, Outdated = 2, NotRunning = 3, NoAccess = 4 }

    /// <summary>The app's end of the pipe. Connects in the background whenever the helper is there.</summary>
    public sealed class HelperClient : IDisposable
    {
        public const string PipeName = "DoubleScreen.Helper." + HelperInstaller.Version;
        private const int ReplyTimeoutMs = 500;
        private const int RetryMs = 2000;

        private readonly string _name;
        private readonly Func<bool> _installed;
        private readonly bool _systemOnly;
        private readonly object _gate = new object();
        private readonly ManualResetEvent _stop = new ManualResetEvent(false);
        private NamedPipeClientStream _pipe;
        private volatile bool _noAccess;

        /// <param name="systemOnly">Only trust a pipe made with System rights. The tests cannot make one.</param>
        public HelperClient(string name, Func<bool> installed, bool systemOnly)
        {
            _name = name; _installed = installed; _systemOnly = systemOnly;
            new Thread(ConnectLoop) { IsBackground = true, Name = "Helper connection" }.Start();
        }

        public bool Available { get { lock (_gate) return _pipe != null; } }

        private void ConnectLoop()
        {
            do
            {
                if (Available || !_installed()) continue;
                var pipe = new NamedPipeClientStream(".", _name, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
                try
                {
                    pipe.Connect(200);
                    if (_systemOnly && !IsMadeBySystem(pipe))
                    {
                        Log.Write("Another program is posing as the helper. Not using it.");
                        pipe.Dispose();
                        continue;
                    }
                    lock (_gate)
                    {
                        if (_stop.WaitOne(0)) { pipe.Dispose(); return; }
                        _pipe = pipe;
                    }
                    Log.Write("Helper connected");
                }
                catch (TimeoutException) { pipe.Dispose(); }
                catch (IOException) { pipe.Dispose(); }
                catch (UnauthorizedAccessException) { pipe.Dispose(); }
            } while (!_stop.WaitOne(RetryMs));
        }

        /// <summary>Why input could not go through the helper just now.</summary>
        public HelperProblem Problem
        {
            get
            {
                return !_installed() ? HelperProblem.Missing : HelperInstaller.IsOutdated ? HelperProblem.Outdated
                    : _noAccess ? HelperProblem.NoAccess : HelperProblem.NotRunning;
            }
        }

        /// <param name="pc">The PC whose helper has the problem.</param>
        public static string Explain(HelperProblem problem, string pc)
        {
            switch (problem)
            {
                case HelperProblem.Missing: return "Open the DoubleScreen settings on " + pc + " and press Install helper.";
                case HelperProblem.Outdated: return "Open the DoubleScreen settings on " + pc + " and press Update helper.";
                case HelperProblem.NoAccess: return "Windows refuses the helper on " + pc + ". Its log says why: Program Files\\DoubleScreen\\helper.log";
                default: return "The helper on " + pc + " does not answer. Open the DoubleScreen settings there to see if it is running.";
            }
        }

        /// <summary>
        /// A normal program may not look up which program a System process runs, but it can read who owns the pipe.
        /// Windows lets only System and elevated programs create things owned by these two accounts.
        /// </summary>
        public static bool IsMadeBySystem(PipeStream pipe)
        {
            var owner = (SecurityIdentifier)pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier));
            return owner.IsWellKnown(WellKnownSidType.LocalSystemSid) || owner.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid);
        }

        /// <returns>False if the helper is not there or did not answer; the input was then not handled.</returns>
        public bool Send(Message m)
        {
            lock (_gate)
            {
                if (_pipe == null) return false;
                try
                {
                    byte[] data = m.Encode();
                    var frame = new byte[data.Length + 1];
                    frame[0] = (byte)data.Length;
                    Buffer.BlockCopy(data, 0, frame, 1, data.Length);
                    IAsyncResult write = _pipe.BeginWrite(frame, 0, frame.Length, null, null);
                    if (write.AsyncWaitHandle.WaitOne(ReplyTimeoutMs))
                    {
                        _pipe.EndWrite(write);
                        var reply = new byte[1];
                        IAsyncResult read = _pipe.BeginRead(reply, 0, 1, null, null);
                        if (read.AsyncWaitHandle.WaitOne(ReplyTimeoutMs) && _pipe.EndRead(read) == 1)
                        {
                            _noAccess = reply[0] == HelperServer.NoAccess;
                            return !_noAccess;
                        }
                    }
                }
                catch (IOException) { }
                catch (ObjectDisposedException) { }
                catch (InvalidOperationException) { }
                _pipe.Dispose();
                _pipe = null;
            }
            Log.Write("Helper disconnected");
            return false;
        }

        public void Dispose()
        {
            _stop.Set();
            lock (_gate)
            {
                if (_pipe != null) _pipe.Dispose();
                _pipe = null;
            }
        }
    }
}
