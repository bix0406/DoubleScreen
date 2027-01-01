using System;
using System.Collections.Generic;
using System.Threading;
using DoubleScreen.Core;

namespace DoubleScreen.Sharing
{
    /// <summary>
    /// Reads items of the other PC in order, asking ahead so that neither distance nor many small files slow it down.
    /// The amount asked for grows while answers come quickly and shrinks when they start to queue up, which
    /// keeps room on the connection for the mouse and keyboard.
    /// </summary>
    public sealed class RemoteReader
    {
        public const int BlockSize = 32 * 1024;
        private const int MinWindow = 2 * BlockSize, StartWindow = 8 * BlockSize, MaxWindow = 4 * 1024 * 1024, MaxAhead = 8 * 1024 * 1024;
        private const int QueueingMs = 60;

        private sealed class Block { public int Id, Item, Count, Sent; public long Offset; public byte[] Data; }

        private readonly ClipEndpoint _endpoint;
        private readonly int _manifest, _firstItem;
        private readonly long[] _sizes;
        private readonly object _gate = new object();
        private readonly LinkedList<Block> _blocks = new LinkedList<Block>();
        private int _nextItem;
        private long _nextOffset;
        private int _inFlight, _ahead;
        private double _window = StartWindow;
        private bool _congested;
        private int _fastest = int.MaxValue;
        private TransferException _error;

        /// <param name="firstItem">Number of the item that sizes[0] belongs to.</param>
        public RemoteReader(ClipEndpoint endpoint, int manifest, int firstItem, long[] sizes)
        {
            _endpoint = endpoint; _manifest = manifest; _firstItem = firstItem; _sizes = sizes;
        }

        /// <summary>Fills the buffer as far as the item goes; fewer bytes than asked for means its end.</summary>
        public int Read(int item, long offset, byte[] target, int count)
        {
            int index = item - _firstItem, done = 0;
            long size = _sizes[index];
            lock (_gate)
            {
                while (done < count && offset < size)
                {
                    if (_error != null) throw _error;
                    Position(index, offset);
                    Ask();
                    Block b = _blocks.First.Value;
                    if (b.Data == null)
                    {
                        Monitor.Wait(_gate, 1000);
                        continue;
                    }
                    int from = (int)(offset - b.Offset), n = Math.Min(count - done, b.Count - from);
                    Buffer.BlockCopy(b.Data, from, target, done, n);
                    done += n;
                    offset += n;
                    if (from + n == b.Count) Drop();
                }
            }
            return done;
        }

        public void Fail(TransferException error)
        {
            lock (_gate)
            {
                if (_error == null) _error = error;
                while (_blocks.Count > 0) Drop();
                Monitor.PulseAll(_gate);
            }
        }

        /// <summary>Makes the first block the one that holds this position. Anything skipped over is forgotten.</summary>
        private void Position(int index, long offset)
        {
            bool known = false;
            foreach (Block b in _blocks) if (Holds(b, index, offset)) { known = true; break; }
            while (_blocks.Count > 0 && !(known && Holds(_blocks.First.Value, index, offset))) Drop();
            if (known) return;
            _nextItem = index;
            _nextOffset = offset;
        }

        private static bool Holds(Block b, int index, long offset)
        {
            return b.Item == index && offset >= b.Offset && offset < b.Offset + b.Count;
        }

        private void Drop()
        {
            Block b = _blocks.First.Value;
            _blocks.RemoveFirst();
            _ahead -= b.Count;
            if (b.Data != null) return;
            _inFlight -= b.Count;
            _endpoint.Forget(b.Id);
        }

        private void Ask()
        {
            while (_inFlight < _window && _ahead < MaxAhead)
            {
                while (_nextItem < _sizes.Length && _nextOffset >= _sizes[_nextItem]) { _nextItem++; _nextOffset = 0; }
                if (_nextItem == _sizes.Length) return;
                var b = new Block
                {
                    Item = _nextItem, Offset = _nextOffset, Count = (int)Math.Min(BlockSize, _sizes[_nextItem] - _nextOffset), Sent = Environment.TickCount
                };
                _nextOffset += b.Count;
                _inFlight += b.Count;
                _ahead += b.Count;
                _blocks.AddLast(b);
                b.Id = _endpoint.Ask(new Message { Type = MessageType.ClipRead, B = _manifest, C = b.Item + _firstItem, D = b.Count, L = b.Offset },
                    (m, error) => Answer(b, m, error));
            }
        }

        private void Answer(Block b, Message m, TransferException error)
        {
            if (error == null && m.Data.Length != b.Count) error = new TransferException("The other PC sent incomplete data.");
            if (error != null) { Fail(error); return; }
            lock (_gate)
            {
                if (_error != null || b.Data != null || !_blocks.Contains(b)) return;
                b.Data = m.Data;
                _inFlight -= b.Count;
                int took = unchecked(Environment.TickCount - b.Sent);
                _fastest = Math.Min(_fastest, took);
                if (took > _fastest + QueueingMs)
                {
                    _congested = true;
                    _window = Math.Max(MinWindow, _window * 0.95);
                }
                else _window = Math.Min(MaxWindow, _window + (_congested ? (double)BlockSize * BlockSize / _window : BlockSize));
                Ask();
                Monitor.PulseAll(_gate);
            }
        }
    }
}
