using System;
using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;

namespace ECSave
{
    internal sealed class SaveEncryptionRecords : IDisposable
    {
        internal const uint Magic = 0x45534345;
        internal const int HeaderSize = 21;
        internal const int BlockSize = 64 * 1024;
        private const byte XChaCha20Poly1305Profile = 1;
        private const int SequenceOffset = HeaderSize;
        private const int LengthOffset = SequenceOffset + sizeof(ulong);

        private readonly ISaveRecordCipher _cipher;
        private readonly byte[] _aad = new byte[LengthOffset + sizeof(uint)];
        private readonly byte[] _tag = new byte[16];
        private ulong _sequence;

        internal static bool SupportsProfile(byte profile) => profile == XChaCha20Poly1305Profile;

        internal SaveEncryptionRecords(byte[] header, byte[] key)
        {
            _cipher = header[4] switch
            {
                XChaCha20Poly1305Profile => new XChaCha20Poly1305(key, header.AsSpan(5)),
                _ => throw new InvalidDataException("Unsupported ECSave encryption profile.")
            };
            header.CopyTo(_aad, 0);
        }

        internal static byte[] CreateHeader()
        {
            var header = new byte[HeaderSize];
            BinaryPrimitives.WriteUInt32LittleEndian(header, Magic);
            header[4] = XChaCha20Poly1305Profile;
            using var rng = RandomNumberGenerator.Create();
            var noncePrefix = new byte[16];
            rng.GetBytes(noncePrefix);
            noncePrefix.CopyTo(header, 5);
            return header;
        }

        internal void Write(Stream destination, byte[] buffer, int count)
        {
            ulong sequence = NextSequence();
            BinaryPrimitives.WriteUInt32LittleEndian(_aad.AsSpan(LengthOffset), (uint)count);
            var bytes = buffer.AsSpan(0, count);
            _cipher.Seal(sequence, _aad, bytes, bytes, _tag);
            destination.Write(_aad, LengthOffset, sizeof(uint));
            destination.Write(buffer, 0, count);
            destination.Write(_tag, 0, _tag.Length);
        }

        internal int Read(Stream source, byte[] buffer)
        {
            ulong sequence = NextSequence();
            ReadExactly(source, _aad, LengthOffset, sizeof(uint));
            uint count = BinaryPrimitives.ReadUInt32LittleEndian(_aad.AsSpan(LengthOffset));
            if (count > BlockSize) throw new InvalidDataException("Invalid encrypted ECSave record length.");
            var bytes = buffer.AsSpan(0, (int)count);
            ReadExactly(source, buffer, 0, bytes.Length);
            ReadExactly(source, _tag, 0, _tag.Length);
            if (!_cipher.Open(sequence, _aad, bytes, _tag, bytes))
                throw new InvalidDataException("Encrypted ECSave authentication failed.");
            if (count == 0 && source.Read(_tag, 0, 1) != 0)
                throw new InvalidDataException("Extra data after the encrypted ECSave terminator.");
            return (int)count;
        }

        internal static void ReadExactly(Stream source, byte[] buffer, int offset, int count)
        {
            while (count > 0)
            {
                int read = source.Read(buffer, offset, count);
                if (read == 0) throw new EndOfStreamException("Incomplete encrypted ECSave file.");
                offset += read;
                count -= read;
            }
        }

        private ulong NextSequence()
        {
            if (_sequence == ulong.MaxValue) throw new InvalidDataException("Too many encrypted ECSave records.");
            BinaryPrimitives.WriteUInt64LittleEndian(_aad.AsSpan(SequenceOffset), _sequence);
            return _sequence++;
        }

        public void Dispose() => _cipher.Dispose();
    }
}
