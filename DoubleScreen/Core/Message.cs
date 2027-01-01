using System;
using System.IO;
using System.Text;

namespace DoubleScreen.Core
{
    public enum Role : byte { Controller = 1, Controlled = 2 }

    public enum MessageType : byte
    {
        Hello = 1, Screens = 2, Ping = 3, Pong = 4,
        Enter = 10, Leave = 11, Move = 12, Button = 13, Wheel = 14, Key = 15,
        LockKey = 16, // only from the app to the helper on the same PC
        Blocked = 17,
        // Clipboard sharing. Everything from ClipOffer up has the extra fields D, L and Data.
        ClipOffer = 20, ClipManifest = 21, ClipReady = 22, ClipRead = 23, ClipData = 24, ClipFail = 25, ClipMoved = 26, ClipMoveResult = 27
    }

    [Flags]
    public enum KeyFlags { None = 0, Up = 1, Extended = 2 }

    /// <summary>One protocol message. A, B and C mean different things per type; use the factory methods.</summary>
    public sealed class Message
    {
        private const int MaxMonitors = 32;
        private const int MaxCoordinate = 1000000;

        public MessageType Type;
        public int A, B, C, D;
        public long L;
        public byte[] Data;
        public Role Role;
        public string Name;
        public ScreenLayout Layout;

        public static Message Hello(Role role, string name, ScreenLayout layout)
        {
            return new Message { Type = MessageType.Hello, Role = role, Name = name, Layout = layout };
        }
        public static Message Screens(ScreenLayout layout) { return new Message { Type = MessageType.Screens, Layout = layout }; }
        public static Message Ping(int tick) { return new Message { Type = MessageType.Ping, A = tick }; }
        public static Message Pong(int tick) { return new Message { Type = MessageType.Pong, A = tick }; }
        public static Message Enter(PointI p) { return new Message { Type = MessageType.Enter, A = p.X, B = p.Y }; }
        public static Message Leave() { return new Message { Type = MessageType.Leave }; }
        public static Message Move(PointI p) { return new Message { Type = MessageType.Move, A = p.X, B = p.Y }; }
        /// <param name="button">0 left, 1 right, 2 middle, 3 X1, 4 X2</param>
        public static Message Button(int button, bool down) { return new Message { Type = MessageType.Button, A = button, B = down ? 1 : 0 }; }
        public static Message Wheel(int delta, bool horizontal) { return new Message { Type = MessageType.Wheel, A = delta, B = horizontal ? 1 : 0 }; }
        public static Message Key(int vk, int scan, KeyFlags flags) { return new Message { Type = MessageType.Key, A = vk, B = scan, C = (int)flags }; }

        /// <summary>Keeps Win+L from locking this PC, or lets it again.</summary>
        public static Message LockKey(bool hold) { return new Message { Type = MessageType.LockKey, A = hold ? 1 : 0 }; }

        /// <summary>The controlled PC cannot use the input it gets.</summary>
        public static Message Blocked(int helperProblem, bool passwordScreen) { return new Message { Type = MessageType.Blocked, A = helperProblem, B = passwordScreen ? 1 : 0 }; }

        public bool IsClipboard { get { return Type >= MessageType.ClipOffer; } }

        public byte[] Encode()
        {
            using (var ms = new MemoryStream())
            using (var w = new BinaryWriter(ms, Encoding.UTF8))
            {
                w.Write((byte)Type);
                if (Type == MessageType.Hello)
                {
                    w.Write((byte)Role);
                    w.Write(Name ?? "");
                }
                if (Type == MessageType.Hello || Type == MessageType.Screens)
                {
                    int count = Math.Min(MaxMonitors, Layout.Monitors.Length);
                    w.Write((byte)count);
                    for (int i = 0; i < count; i++)
                    {
                        var m = Layout.Monitors[i];
                        w.Write(m.Left); w.Write(m.Top); w.Write(m.Right); w.Write(m.Bottom);
                    }
                }
                else
                {
                    w.Write(A); w.Write(B); w.Write(C);
                    if (IsClipboard)
                    {
                        w.Write(D); w.Write(L);
                        w.Write(Data == null ? 0 : Data.Length);
                        if (Data != null) w.Write(Data);
                    }
                }
                w.Flush();
                return ms.ToArray();
            }
        }

        public static Message Decode(byte[] data)
        {
            try
            {
                using (var r = new BinaryReader(new MemoryStream(data), Encoding.UTF8))
                {
                    var m = new Message { Type = (MessageType)r.ReadByte() };
                    if (m.Type == MessageType.Hello)
                    {
                        m.Role = (Role)r.ReadByte();
                        m.Name = r.ReadString();
                        if (m.Name.Length > 64) m.Name = m.Name.Substring(0, 64);
                    }
                    if (m.Type == MessageType.Hello || m.Type == MessageType.Screens)
                    {
                        int count = r.ReadByte();
                        if (count == 0 || count > MaxMonitors) throw new InvalidDataException("Bad monitor count.");
                        var rects = new RectI[count];
                        for (int i = 0; i < count; i++)
                        {
                            rects[i] = new RectI(Coordinate(r), Coordinate(r), Coordinate(r), Coordinate(r));
                            if (rects[i].Width <= 0 || rects[i].Height <= 0) throw new InvalidDataException("Bad monitor size.");
                        }
                        m.Layout = new ScreenLayout(rects);
                    }
                    else
                    {
                        m.A = r.ReadInt32(); m.B = r.ReadInt32(); m.C = r.ReadInt32();
                        if (m.IsClipboard)
                        {
                            m.D = r.ReadInt32(); m.L = r.ReadInt64();
                            int length = r.ReadInt32();
                            if (length < 0 || length > data.Length) throw new InvalidDataException("Bad data length.");
                            m.Data = r.ReadBytes(length);
                            if (m.Data.Length != length) throw new InvalidDataException("Truncated message.");
                        }
                    }
                    return m;
                }
            }
            catch (IOException) { throw new InvalidDataException("Truncated message."); }
            catch (ArgumentException) { throw new InvalidDataException("Malformed message."); }
            catch (FormatException) { throw new InvalidDataException("Malformed message."); }
        }

        private static int Coordinate(BinaryReader r)
        {
            int v = r.ReadInt32();
            if (v < -MaxCoordinate || v > MaxCoordinate) throw new InvalidDataException("Bad coordinate.");
            return v;
        }
    }
}
