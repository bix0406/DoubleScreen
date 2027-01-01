using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace DoubleScreen.Core
{
    public sealed class LinkOptions
    {
        public Role Role;
        /// <summary>True: wait for the other PC. False: connect to Host.</summary>
        public bool Listen;
        /// <summary>Accept connections from this PC only. Used by the tests.</summary>
        public bool LoopbackOnly;
        public string Host;
        public int Port;
        public string PairingCode;
        public string Name;
        public Func<ScreenLayout> Screens;
    }

    /// <summary>
    /// Keeps one authenticated session with the other PC alive, over a single TCP connection that either side may open.
    /// An open TCP connection does not prove the other app is there, so only a completed handshake counts as connected.
    /// </summary>
    public sealed class Link : IDisposable
    {
        private const int HandshakeTimeoutMs = 20000; // generous, for slow networks
        private const int SilenceTimeoutMs = 4000;   // both sides ping every second
        private const int RetryMs = 2000;
        private const int MaxPendingHandshakes = 8;

        private readonly LinkOptions _options;
        private readonly object _gate = new object();
        private readonly ManualResetEvent _stop = new ManualResetEvent(false);
        private readonly HashSet<TcpClient> _clients = new HashSet<TcpClient>();
        private byte[] _masterKey;
        private TcpListener _listener;
        private Session _current;
        private int _pending;
        private volatile bool _disposed;

        public event Action<Session> Connected;
        public event Action<Session, Message> Received;
        /// <summary>The live session ended; the argument says why.</summary>
        public event Action<Session, string> Disconnected;
        /// <summary>Progress text while there is no session. The flag marks a problem that needs the user's attention.</summary>
        public event Action<string, bool> Progress;

        public Link(LinkOptions options) { _options = options; }

        public void Start()
        {
            var t = new Thread(() =>
            {
                _masterKey = SecureChannel.DeriveMasterKey(_options.PairingCode); // slow, so not on the caller's thread
                if (_options.Listen) ListenLoop(); else ConnectLoop();
            }) { IsBackground = true, Name = "Link" };
            t.Start();
        }

        public void Send(Message message)
        {
            Session s;
            lock (_gate) s = _current;
            if (s != null) s.Send(message);
        }

        private void ListenLoop()
        {
            while (!_disposed)
            {
                try
                {
                    TcpListener listener;
                    if (_options.LoopbackOnly) listener = new TcpListener(IPAddress.Loopback, _options.Port);
                    else if (Socket.OSSupportsIPv6) { listener = new TcpListener(IPAddress.IPv6Any, _options.Port); listener.Server.DualMode = true; }
                    else listener = new TcpListener(IPAddress.Any, _options.Port);
                    listener.ExclusiveAddressUse = true;
                    listener.Start();
                    lock (_gate)
                    {
                        if (_disposed) { listener.Stop(); return; }
                        _listener = listener;
                    }
                    Report("Waiting for the connecting app on port " + _options.Port, false);
                    while (!_disposed)
                    {
                        TcpClient client = listener.AcceptTcpClient();
                        if (Interlocked.Increment(ref _pending) > MaxPendingHandshakes)
                        {
                            Interlocked.Decrement(ref _pending);
                            client.Close();
                            continue;
                        }
                        var t = new Thread(() =>
                        {
                            string problem = RunSession(client, true, () => Interlocked.Decrement(ref _pending));
                            if (problem != null) Report(problem, true);
                        }) { IsBackground = true, Name = "Link session" };
                        t.Start();
                    }
                }
                catch (Exception ex)
                {
                    if (_disposed) return;
                    var se = ex as SocketException;
                    Report(se != null && se.SocketErrorCode == SocketError.AddressAlreadyInUse
                        ? "Port " + _options.Port + " is already used by another program on this PC. Choose a different port."
                        : "Cannot listen on port " + _options.Port + ": " + ex.Message, true);
                    lock (_gate) { if (_listener != null) { _listener.Stop(); _listener = null; } }
                }
                _stop.WaitOne(RetryMs);
            }
        }

        private void ConnectLoop()
        {
            string target = _options.Host + ":" + _options.Port;
            Report("Connecting to " + target, false);
            while (!_disposed)
            {
                string problem;
                TcpClient client = null;
                try
                {
                    client = Dial(_options.Host, _options.Port);
                    problem = RunSession(client, false, null);
                }
                catch (Exception ex)
                {
                    if (client != null) client.Close();
                    problem = "Cannot reach " + target + ": " + Describe(ex);
                }
                if (_disposed) return;
                if (problem != null) Report(problem, true);
                _stop.WaitOne(RetryMs);
            }
        }

        private static TcpClient Dial(string host, int port)
        {
            Exception last = null;
            foreach (IPAddress address in Dns.GetHostAddresses(host))
            {
                var client = new TcpClient(address.AddressFamily);
                try
                {
                    IAsyncResult pending = client.BeginConnect(address, port, null, null);
                    if (!pending.AsyncWaitHandle.WaitOne(5000)) throw new TimeoutException("No answer.");
                    client.EndConnect(pending);
                    return client;
                }
                catch (Exception ex) { client.Close(); last = ex; }
            }
            throw last ?? new SocketException((int)SocketError.HostNotFound);
        }

        /// <summary>Runs until the connection ends. Returns a problem to show, or null if there is nothing to add.</summary>
        private string RunSession(TcpClient client, bool isServer, Action handshakeDone)
        {
            Session session = null;
            SecureChannel channel = null;
            bool live = false;
            string reason;
            lock (_gate)
            {
                if (_disposed) { client.Close(); if (handshakeDone != null) handshakeDone(); return null; }
                _clients.Add(client);
            }
            // A deadline for the whole handshake: a peer that trickles bytes must not hold the slot.
            var deadline = new Timer(_ => client.Close(), null, HandshakeTimeoutMs, Timeout.Infinite);
            try
            {
                client.NoDelay = true;
                client.SendTimeout = SilenceTimeoutMs;
                client.ReceiveTimeout = HandshakeTimeoutMs;
                NetworkStream stream = client.GetStream();
                channel = SecureChannel.Handshake(stream, _masterKey, isServer);
                byte[] hello = channel.Seal(Message.Hello(_options.Role, _options.Name, _options.Screens()).Encode());
                stream.Write(hello, 0, hello.Length);
                Message peer = Message.Decode(channel.Read());
                if (peer.Type != MessageType.Hello) throw new InvalidDataException("Unexpected reply.");
                if (peer.Role == _options.Role)
                    return _options.Role == Role.Controller
                        ? "Both PCs are set to have the keyboard and mouse. Change one of them."
                        : "Both PCs are set to be controlled. Change one of them.";
                deadline.Dispose();
                client.ReceiveTimeout = SilenceTimeoutMs;

                session = new Session(client, channel, stream, peer);
                Session previous;
                lock (_gate)
                {
                    if (_disposed) return null;
                    previous = _current;
                    _current = session;
                    live = true;
                }
                // The other PC reconnected before we noticed the old connection was dead.
                if (previous != null)
                {
                    previous.Close();
                    Raise(Disconnected, previous, "Reconnected");
                }
                if (handshakeDone != null) { handshakeDone(); handshakeDone = null; }
                session.StartWriter();
                var connected = Connected;
                if (connected != null) connected(session);

                while (true)
                {
                    Message m = Message.Decode(channel.Read());
                    if (m.Type == MessageType.Ping) session.Send(Message.Pong(m.A));
                    else if (m.Type == MessageType.Pong) session.LatencyMs = unchecked(Environment.TickCount - m.A);
                    else
                    {
                        lock (_gate) if (_current != session) return null;
                        var received = Received;
                        if (received != null) received(session, m);
                    }
                }
            }
            catch (PairingException ex) { reason = ex.Message; }
            catch (InvalidDataException ex)
            {
                reason = ex.Message;
                if (!live && isServer) { ReportFailedArrival(client); reason = null; }
            }
            catch (Exception ex)
            {
                if (live) reason = "Connection lost: " + Describe(ex);
                else if (isServer) { ReportFailedArrival(client); reason = null; }
                else reason = "The waiting app did not answer. Check that it is running, that the address and port are right, and that Windows Firewall allows it.";
            }
            finally
            {
                deadline.Dispose();
                if (handshakeDone != null) handshakeDone();
                if (session != null) session.Close();
                client.Close();
                lock (_gate) _clients.Remove(client);
            }

            if (!live)
            {
                // A failed stranger must not overwrite the status of a healthy session.
                lock (_gate) return _disposed || _current != null ? null : reason;
            }
            lock (_gate)
            {
                if (_current != session) return null;
                _current = null;
            }
            Raise(Disconnected, session, reason);
            return null;
        }

        /// <summary>
        /// Shows in the waiting app that something did get through, which tells a cut connection from a blocked port.
        /// Not marked as a problem, because port checks also connect and hang up.
        /// </summary>
        private void ReportFailedArrival(TcpClient client)
        {
            string from = "";
            try
            {
                IPAddress a = ((IPEndPoint)client.Client.RemoteEndPoint).Address;
                from = " from " + (a.IsIPv4MappedToIPv6 ? a.MapToIPv4() : a);
            }
            catch (Exception) { } // already closed
            Report("Waiting for the connecting app on port " + _options.Port + ". A connection" + from + " at " + DateTime.Now.ToString("HH:mm:ss") +
                " ended before DoubleScreen answered.", false);
        }

        private static string Describe(Exception ex)
        {
            var socket = ex as SocketException ?? ex.InnerException as SocketException;
            if (socket != null)
            {
                switch (socket.SocketErrorCode)
                {
                    case SocketError.ConnectionRefused: return "nothing is listening there.";
                    case SocketError.TimedOut: return "no answer.";
                    case SocketError.HostNotFound:
                    case SocketError.NoData: return "that address does not exist.";
                    case SocketError.ConnectionReset:
                    case SocketError.ConnectionAborted: return "the connection was closed.";
                }
                return socket.Message;
            }
            return ex is TimeoutException ? "no answer." : ex is ObjectDisposedException ? "the connection was closed." : ex.Message;
        }

        private static void Raise(Action<Session, string> handler, Session s, string reason)
        {
            if (handler != null) handler(s, reason);
        }

        private void Report(string text, bool problem)
        {
            lock (_gate) if (_disposed || _current != null) return;
            var p = Progress;
            if (p != null) p(text, problem);
        }

        public void Dispose()
        {
            TcpClient[] clients;
            Session current;
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                current = _current;
                _current = null;
                clients = new TcpClient[_clients.Count];
                _clients.CopyTo(clients);
                if (_listener != null) _listener.Stop();
            }
            _stop.Set();
            if (current != null) current.Close();
            foreach (var c in clients) c.Close();
        }
    }

    /// <summary>One live connection. Send never blocks, so it is safe to call from an input hook.</summary>
    public sealed class Session
    {
        private const int PingMs = 1000;
        private const int MaxQueued = 10000;

        private readonly TcpClient _client;
        private readonly SecureChannel _channel;
        private readonly Stream _stream;
        private readonly List<Message> _queue = new List<Message>();
        private readonly Queue<Message> _bulk = new Queue<Message>(); // file contents, sent only when nothing else waits
        private bool _closed;

        public readonly string PeerName;
        public readonly ScreenLayout PeerLayout;
        public volatile int LatencyMs = -1;

        internal Session(TcpClient client, SecureChannel channel, Stream stream, Message hello)
        {
            _client = client; _channel = channel; _stream = stream;
            PeerName = string.IsNullOrWhiteSpace(hello.Name) ? "the other PC" : hello.Name;
            PeerLayout = hello.Layout;
        }

        public void Send(Message message)
        {
            lock (_queue)
            {
                if (_closed) return;
                if (message.Type == MessageType.ClipData)
                {
                    _bulk.Enqueue(message);
                    Monitor.Pulse(_queue);
                    return;
                }
                int last = _queue.Count - 1;
                // On a slow link only the newest pointer position matters; never let moves pile up into lag.
                if (message.Type == MessageType.Move && last >= 0 && _queue[last].Type == MessageType.Move) _queue[last] = message;
                else _queue.Add(message);
                if (_queue.Count > MaxQueued) _client.Close();
                Monitor.Pulse(_queue);
            }
        }

        internal void StartWriter()
        {
            new Thread(WriteLoop) { IsBackground = true, Name = "Link writer", Priority = ThreadPriority.AboveNormal }.Start();
        }

        private void WriteLoop()
        {
            try
            {
                int lastPing = unchecked(Environment.TickCount - PingMs);
                while (true)
                {
                    Message[] batch;
                    lock (_queue)
                    {
                        int wait = PingMs - unchecked(Environment.TickCount - lastPing);
                        if (_queue.Count == 0 && _bulk.Count == 0 && !_closed && wait > 0) Monitor.Wait(_queue, wait);
                        if (_closed) return;
                        if (unchecked(Environment.TickCount - lastPing) >= PingMs)
                        {
                            lastPing = Environment.TickCount;
                            _queue.Add(Message.Ping(lastPing));
                        }
                        // Two blocks at a time, so that input never waits behind a long run of file data.
                        for (int i = 0; i < 2 && _bulk.Count > 0; i++) _queue.Add(_bulk.Dequeue());
                        batch = _queue.ToArray();
                        _queue.Clear();
                    }
                    if (batch.Length == 0) continue;
                    using (var ms = new MemoryStream())
                    {
                        foreach (var m in batch)
                        {
                            byte[] frame = _channel.Seal(m.Encode());
                            ms.Write(frame, 0, frame.Length);
                        }
                        _stream.Write(ms.GetBuffer(), 0, (int)ms.Length);
                    }
                }
            }
            catch (Exception)
            {
                _client.Close(); // the reader notices and reports the disconnect
            }
        }

        internal void Close()
        {
            lock (_queue)
            {
                _closed = true;
                Monitor.Pulse(_queue);
            }
            _client.Close();
        }
    }
}
