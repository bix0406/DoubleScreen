using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace DoubleScreen.Core
{
    /// <summary>The peer spoke our protocol but proved it does not hold the same pairing code.</summary>
    public sealed class PairingException : Exception
    {
        public PairingException(string message) : base(message) { }
    }

    /// <summary>
    /// Encrypted, authenticated framing over any stream. Both sides prove knowledge of the pairing code.
    /// Frame: 2-byte length, AES-256-CTR ciphertext, 16-byte truncated HMAC-SHA256 over (sequence, length, ciphertext).
    /// Keys are fresh per connection and per direction, so old traffic cannot be replayed or reflected.
    /// </summary>
    public sealed class SecureChannel
    {
        /// <summary>Any length works, but shorter codes than this can realistically be guessed.</summary>
        public const int StrongCodeLength = 16;
        private const int NonceSize = 32, TagSize = 16, MaxFrame = 65000;
        private static readonly byte[] Magic = { (byte)'D', (byte)'S', (byte)'C', (byte)'R', 1 };
        private const string CodeAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789"; // 32 symbols, no I, O, 0 or 1

        private readonly Stream _stream;
        private readonly Direction _send, _receive;

        private SecureChannel(Stream stream, Direction send, Direction receive)
        {
            _stream = stream; _send = send; _receive = receive;
        }

        /// <summary>Random 100-bit code such as ABCDE-FGHJK-LMNPQ-RSTUV.</summary>
        public static string GenerateCode()
        {
            var bytes = new byte[20];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(bytes);
            var sb = new StringBuilder();
            for (int i = 0; i < bytes.Length; i++)
            {
                if (i > 0 && i % 5 == 0) sb.Append('-');
                sb.Append(CodeAlphabet[bytes[i] & 31]);
            }
            return sb.ToString();
        }

        /// <summary>Ignores case, spaces and dashes so the code can be retyped by hand.</summary>
        public static string NormalizeCode(string code)
        {
            var sb = new StringBuilder();
            foreach (char c in code ?? "")
                if (!char.IsWhiteSpace(c) && c != '-') sb.Append(char.ToUpperInvariant(c));
            return sb.Length > 0 ? sb.ToString() : (code ?? "").Trim(); // a code made only of dashes still counts
        }

        /// <summary>Slow on purpose (stretches weak codes). Call once and keep the result.</summary>
        public static byte[] DeriveMasterKey(string code)
        {
            using (var kdf = new Rfc2898DeriveBytes(Encoding.UTF8.GetBytes(NormalizeCode(code)),
                Encoding.ASCII.GetBytes("DoubleScreen pairing v1"), 200000))
                return kdf.GetBytes(32);
        }

        /// <param name="isServer">True on the side that accepted the TCP connection.</param>
        public static SecureChannel Handshake(Stream stream, byte[] masterKey, bool isServer)
        {
            var mine = new byte[NonceSize];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(mine);
            var hello = new byte[Magic.Length + NonceSize];
            Buffer.BlockCopy(Magic, 0, hello, 0, Magic.Length);
            Buffer.BlockCopy(mine, 0, hello, Magic.Length, NonceSize);
            stream.Write(hello, 0, hello.Length);

            var theirs = ReadExactly(stream, hello.Length);
            for (int i = 0; i < Magic.Length; i++)
                if (theirs[i] != Magic[i]) throw new InvalidDataException("The program that answered is not a compatible DoubleScreen.");

            var seed = new byte[NonceSize * 2];
            Buffer.BlockCopy(mine, 0, seed, isServer ? NonceSize : 0, NonceSize);
            Buffer.BlockCopy(theirs, Magic.Length, seed, isServer ? 0 : NonceSize, NonceSize);
            byte[] session = Hmac(masterKey, seed);
            var toServer = new Direction(Hmac(session, "client encrypt"), Hmac(session, "client authenticate"));
            var toClient = new Direction(Hmac(session, "server encrypt"), Hmac(session, "server authenticate"));
            return new SecureChannel(stream, isServer ? toClient : toServer, isServer ? toServer : toClient);
        }

        /// <summary>Encrypts one payload. Not thread safe: one writer at a time.</summary>
        public byte[] Seal(byte[] payload)
        {
            if (payload.Length == 0 || payload.Length > MaxFrame) throw new ArgumentException("Bad payload size.");
            var frame = new byte[2 + payload.Length + TagSize];
            frame[0] = (byte)(payload.Length >> 8);
            frame[1] = (byte)payload.Length;
            Buffer.BlockCopy(payload, 0, frame, 2, payload.Length);
            _send.Crypt(frame, 2, payload.Length);
            byte[] tag = _send.Tag(frame, 2 + payload.Length);
            Buffer.BlockCopy(tag, 0, frame, 2 + payload.Length, TagSize);
            _send.Sequence++;
            return frame;
        }

        /// <summary>Reads and verifies one payload. Not thread safe: one reader at a time.</summary>
        public byte[] Read()
        {
            byte[] header = ReadExactly(_stream, 2);
            int length = (header[0] << 8) | header[1];
            if (length == 0 || length > MaxFrame) throw Rejected();
            byte[] rest = ReadExactly(_stream, length + TagSize);
            var signed = new byte[2 + length];
            signed[0] = header[0]; signed[1] = header[1];
            Buffer.BlockCopy(rest, 0, signed, 2, length);
            byte[] tag = _receive.Tag(signed, signed.Length);
            int diff = 0;
            for (int i = 0; i < TagSize; i++) diff |= tag[i] ^ rest[length + i];
            if (diff != 0) throw Rejected();
            _receive.Crypt(signed, 2, length);
            _receive.Sequence++;
            var payload = new byte[length];
            Buffer.BlockCopy(signed, 2, payload, 0, length);
            return payload;
        }

        private Exception Rejected()
        {
            // The very first frame is where a different pairing code shows up.
            if (_receive.Sequence == 0) return new PairingException("The pairing codes on the two PCs do not match.");
            return new InvalidDataException("Received damaged data.");
        }

        private static byte[] ReadExactly(Stream stream, int count)
        {
            var buffer = new byte[count];
            int got = 0;
            while (got < count)
            {
                int n = stream.Read(buffer, got, count - got);
                if (n <= 0) throw new EndOfStreamException("The connection was closed.");
                got += n;
            }
            return buffer;
        }

        private static byte[] Hmac(byte[] key, string label) { return Hmac(key, Encoding.ASCII.GetBytes(label)); }
        private static byte[] Hmac(byte[] key, byte[] data)
        {
            using (var h = new HMACSHA256(key)) return h.ComputeHash(data);
        }

        private sealed class Direction
        {
            public ulong Sequence;
            private readonly ICryptoTransform _ecb;
            private readonly HMACSHA256 _hmac;

            public Direction(byte[] encryptKey, byte[] macKey)
            {
                var aes = new AesCryptoServiceProvider { Mode = CipherMode.ECB, Padding = PaddingMode.None, Key = encryptKey };
                _ecb = aes.CreateEncryptor();
                _hmac = new HMACSHA256(macKey);
            }

            /// <summary>CTR mode: the counter block is (frame sequence, block index), never reused under one key.</summary>
            public void Crypt(byte[] data, int offset, int count)
            {
                // All counter blocks in one call: one call per block would make file transfers crawl.
                int blocks = (count + 15) / 16;
                var pad = new byte[blocks * 16];
                for (int block = 0; block < blocks; block++)
                {
                    WriteUInt64(pad, block * 16, Sequence);
                    WriteUInt64(pad, block * 16 + 8, (ulong)block);
                }
                _ecb.TransformBlock(pad, 0, pad.Length, pad, 0);
                for (int i = 0; i < count; i++) data[offset + i] ^= pad[i];
            }

            public byte[] Tag(byte[] data, int count)
            {
                var signed = new byte[8 + count];
                WriteUInt64(signed, 0, Sequence);
                Buffer.BlockCopy(data, 0, signed, 8, count);
                return _hmac.ComputeHash(signed); // callers use the first TagSize bytes
            }

            private static void WriteUInt64(byte[] target, int offset, ulong value)
            {
                for (int i = 7; i >= 0; i--) { target[offset + i] = (byte)value; value >>= 8; }
            }
        }
    }
}
