using System;
using System.Threading;
using DoubleScreen.Core;
using DoubleScreen.Helper;
using DoubleScreen.Input;
using DoubleScreen.Sharing;
using Microsoft.Win32;

namespace DoubleScreen
{
    public enum LinkState { Stopped, Waiting, Problem, Connected, InControl }

    public sealed class EngineStatus
    {
        public LinkState State;
        public string Text;
    }

    /// <summary>Joins the network link to the input side for the chosen role.</summary>
    public sealed class Engine : IDisposable
    {
        private readonly object _gate = new object();
        private readonly IInputSink _testSink;
        private Link _link;
        private Controller _controller;
        private Injector _injector;
        private WindowsInputSink _windows;
        private HelperRouteSink _route;
        private HelperClient _helper;
        private KeepAwake _awake;
        private LockKeyGuard _lockKey;
        private ClipboardBridge _clipboard;
        private Session _session;
        private int _generation;

        public EngineStatus Status { get; private set; }

        /// <summary>Raised on any thread.</summary>
        public event Action<EngineStatus> StatusChanged;

        /// <summary>Files of the other PC are being pasted here. Raised on any thread.</summary>
        public event Action<Transfer> TransferStarted;

        /// <summary>Something the user should know now. Raised on any thread.</summary>
        public event Action<string> Notice;

        public Engine() : this(null) { }

        /// <param name="testSink">Receives input instead of Windows. Used by the tests.</param>
        public Engine(IInputSink testSink)
        {
            _testSink = testSink;
            Status = new EngineStatus { State = LinkState.Stopped, Text = "Stopped" };
            SystemEvents.DisplaySettingsChanged += OnDisplaysChanged;
        }

        /// <summary>Round trip to the other PC in milliseconds, or -1.</summary>
        public int LatencyMs
        {
            get { var s = _session; return s == null ? -1 : s.LatencyMs; }
        }

        public void Start(AppSettings settings)
        {
            Stop();
            string problem = settings.Problem();
            if (problem != null)
            {
                SetStatus(LinkState.Stopped, problem);
                return;
            }

            lock (_gate)
            {
                int generation = ++_generation;
                SetStatus(LinkState.Waiting, "Starting\u2026");
                if (settings.Role == Role.Controller)
                {
                    _controller = new Controller(settings.OtherScreen, settings.EdgeSwitching, Hotkey.Parse(settings.SwitchHotkey), settings.PointerSpeed);
                    _controller.ActiveChanged += active => OnControl(generation, active);
                    if (_testSink == null)
                    {
                        HelperClient helper = _helper = MakeHelper();
                        LockKeyGuard lockKey = _lockKey = new LockKeyGuard(helper.Send, () => HelperClient.Explain(helper.Problem, "this PC"));
                        _controller.WinHeld += lockKey.Hold;
                        _controller.LockedToo += () =>
                            Tell("Win+L locked this PC too." + (helper.Available ? "" : " " + HelperClient.Explain(helper.Problem, "this PC")));
                    }
                }
                else
                {
                    IInputSink sink = _testSink;
                    if (sink == null)
                    {
                        _windows = new WindowsInputSink();
                        _helper = MakeHelper();
                        HelperClient helper = _helper;
                        if (settings.KeepAwake) _awake = new KeepAwake();
                        sink = _route = new HelperRouteSink(_windows, new InputProbe(), helper.Send, password => OnBlocked(helper.Problem, password));
                    }
                    _injector = new Injector(sink, _testSink == null ? Native.LockPc : (Action)null);
                }

                if (settings.ShareClipboard && _testSink == null)
                {
                    _clipboard = new ClipboardBridge();
                    _clipboard.TransferStarted += t => { var h = TransferStarted; if (h != null) h(t); };
                }

                _link = new Link(new LinkOptions
                {
                    Role = settings.Role,
                    Listen = settings.Listen,
                    LoopbackOnly = _testSink != null,
                    Host = (settings.Host ?? "").Trim(),
                    Port = settings.Port,
                    PairingCode = settings.Code,
                    Name = Environment.MachineName,
                    Screens = Native.GetScreens
                });
                _link.Progress += (text, bad) => { if (generation == _generation) SetStatus(bad ? LinkState.Problem : LinkState.Waiting, text); };
                _link.Connected += s => OnConnected(generation, s);
                _link.Disconnected += (s, reason) => OnDisconnected(generation, s, reason);
                _link.Received += (s, m) => OnReceived(generation, s, m);
                _link.Start();
            }
        }

        private static HelperClient MakeHelper() { return new HelperClient(HelperClient.PipeName, () => HelperInstaller.IsInstalled, true); }

        public void Stop()
        {
            Link link; Controller controller; Injector injector; HelperClient helper; ClipboardBridge clipboard; KeepAwake awake; LockKeyGuard lockKey;
            lock (_gate)
            {
                _generation++;
                link = _link; controller = _controller; injector = _injector; helper = _helper; clipboard = _clipboard; awake = _awake; lockKey = _lockKey;
                _link = null; _controller = null; _injector = null; _windows = null; _route = null; _helper = null; _session = null; _clipboard = null; _awake = null; _lockKey = null;
            }
            if (controller != null) controller.Dispose();
            if (link != null) link.Dispose();
            if (injector != null) injector.Reset();
            if (lockKey != null) lockKey.Dispose(); // still needs the helper
            if (helper != null) helper.Dispose();
            if (awake != null) awake.Dispose();
            if (clipboard != null) clipboard.Dispose();
            SetStatus(LinkState.Stopped, "Paused");
        }

        /// <summary>Moves control to the other PC, or back.</summary>
        public void ToggleControl()
        {
            var c = _controller;
            if (c != null) c.Toggle();
        }

        private void Tell(string text)
        {
            Log.Write(text);
            var h = Notice;
            if (h != null) h(text);
        }

        private static string BlockedText(HelperProblem problem, bool passwordScreen, string pc)
        {
            return (passwordScreen ? "The password screen of " + pc + " does not accept input. " : "VMware on " + pc + " does not accept input. ") +
                HelperClient.Explain(problem, pc);
        }

        /// <summary>Nobody may be looking at this PC, and when it is locked it cannot show anything, so the other one is told.</summary>
        private void OnBlocked(HelperProblem problem, bool passwordScreen)
        {
            Log.Write(BlockedText(problem, passwordScreen, "this PC"));
            Session s = _session;
            if (s != null) s.Send(Message.Blocked((int)problem, passwordScreen));
        }

        private void OnConnected(int generation, Session s)
        {
            lock (_gate)
            {
                if (generation != _generation) return;
                _session = s;
                if (_controller != null) _controller.SetRemote(s.PeerLayout, s.Send);
                if (_clipboard != null) _clipboard.Attach(s.Send, s.PeerName);
            }
            SetStatus(LinkState.Connected, "Connected to " + s.PeerName);
        }

        private void OnDisconnected(int generation, Session s, string reason)
        {
            ClipboardBridge clipboard;
            lock (_gate)
            {
                if (generation != _generation || (_session != null && _session != s)) return;
                _session = null;
                if (_controller != null) _controller.SetRemote(null, null);
                if (_injector != null) _injector.Reset();
                if (_awake != null) _awake.KeepScreenOn(false);
                clipboard = _clipboard;
            }
            if (clipboard != null) clipboard.Detach("The connection to " + s.PeerName + " was lost.");
            SetStatus(LinkState.Problem, reason.TrimEnd('.') + ". Reconnecting\u2026");
        }

        private void OnReceived(int generation, Session s, Message m)
        {
            bool changed = false, active = false;
            string notice = null;
            ClipboardBridge clipboard = null;
            lock (_gate)
            {
                if (generation != _generation || _session != s) return;
                if (m.IsClipboard) clipboard = _clipboard;
                else if (_controller != null)
                {
                    if (m.Type == MessageType.Screens) _controller.UpdateRemoteScreens(m.Layout);
                    if (m.Type == MessageType.Blocked) notice = BlockedText((HelperProblem)m.A, m.B != 0, s.PeerName);
                }
                else
                {
                    if (m.Type == MessageType.Enter && _route != null) _route.Restart();
                    changed = _injector.Handle(m);
                    active = _injector.Active;
                    if (changed && _awake != null) _awake.KeepScreenOn(active);
                }
            }
            if (clipboard != null) clipboard.Handle(m);
            if (notice != null) Tell(notice);
            if (changed) OnControl(generation, active);
        }

        private void OnControl(int generation, bool active)
        {
            Session s = _session;
            if (generation != _generation || s == null) return;
            if (!active) SetStatus(LinkState.Connected, "Connected to " + s.PeerName);
            else SetStatus(LinkState.InControl, _controller != null ? "Controlling " + s.PeerName : s.PeerName + " is controlling this PC");
        }

        private void OnDisplaysChanged(object sender, EventArgs e)
        {
            lock (_gate)
            {
                if (_controller != null) _controller.UpdateLocalScreens();
                if (_windows == null) return;
                _windows.Screens = Native.GetScreens();
                if (_session != null) _session.Send(Message.Screens(_windows.Screens));
            }
        }

        private void SetStatus(LinkState state, string text)
        {
            var status = new EngineStatus { State = state, Text = text };
            EngineStatus before = Status;
            Status = status;
            if (before.State == state && before.Text == text) return;
            Log.Write(state + ": " + text);
            var h = StatusChanged;
            if (h != null) h(status);
        }

        public void Dispose()
        {
            SystemEvents.DisplaySettingsChanged -= OnDisplaysChanged;
            Stop();
        }
    }
}
