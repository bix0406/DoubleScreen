using System;
using System.Threading;
using DoubleScreen.Core;

namespace DoubleScreen.Helper
{
    /// <summary>
    /// On the PC with the keyboard: has the helper keep Win+L from locking this PC while the Win key is held for the other one. Works on
    /// its own thread, as the keyboard hook must not wait.
    /// </summary>
    public sealed class LockKeyGuard : IDisposable
    {
        private const int RenewMs = 1000;    // the helper gives up by itself when this stops
        private const int LongestMs = 10000; // nobody holds it that long; the release may have been missed
        private const int SettleMs = 500;    // Windows may act on Win+L a moment after the keys are up

        private readonly Func<Message, bool> _helper;
        private readonly Func<string> _problem;
        private readonly AutoResetEvent _changed = new AutoResetEvent(false);
        private readonly Thread _thread;
        private volatile bool _held, _stop;
        private volatile int _since;

        public LockKeyGuard(Func<Message, bool> helper, Func<string> problem)
        {
            _helper = helper; _problem = problem;
            _thread = new Thread(Run) { IsBackground = true, Name = "Win+L" };
            _thread.Start();
        }

        /// <summary>Call when the Win key goes down for the other PC, and when that is over.</summary>
        public void Hold(bool held)
        {
            if (held == _held) return;
            _since = Environment.TickCount;
            _held = held;
            _changed.Set();
        }

        private void Run()
        {
            bool on = false, reported = false;
            while (true)
            {
                _changed.WaitOne(on ? RenewMs : Timeout.Infinite);
                if (!_stop && _held && unchecked(Environment.TickCount - _since) < LongestMs)
                {
                    on = _helper(Message.LockKey(true));
                    if (!on && !reported) Log.Write("Win+L also locks this PC: " + _problem());
                    reported = !on;
                }
                else if (on)
                {
                    if (!_stop && _changed.WaitOne(SettleMs)) { _changed.Set(); continue; }
                    _helper(Message.LockKey(false));
                    on = false;
                }
                if (_stop) return;
            }
        }

        public void Dispose()
        {
            _stop = true;
            _changed.Set();
            _thread.Join(2000);
        }
    }
}
