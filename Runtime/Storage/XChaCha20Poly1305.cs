using System;
using System.Buffers.Binary;
using System.Security.Cryptography;

namespace ECSave
{
    internal interface ISaveRecordCipher : IDisposable
    {
        void Seal(ulong nonceSuffix, ReadOnlySpan<byte> aad, ReadOnlySpan<byte> plaintext,
            Span<byte> ciphertext, Span<byte> tag);
        bool Open(ulong nonceSuffix, ReadOnlySpan<byte> aad, ReadOnlySpan<byte> ciphertext,
            ReadOnlySpan<byte> tag, Span<byte> plaintext);
    }

    internal sealed class XChaCha20Poly1305 : ISaveRecordCipher
    {
        private readonly byte[] _subkey = new byte[32];

        internal XChaCha20Poly1305(ReadOnlySpan<byte> key, ReadOnlySpan<byte> noncePrefix)
        {
            Span<uint> state = stackalloc uint[16];
            Initialize(state, key);
            for (int i = 0; i < 4; i++)
                state[12 + i] = BinaryPrimitives.ReadUInt32LittleEndian(noncePrefix.Slice(i * 4));
            Permute(state);
            for (int i = 0; i < 4; i++)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(_subkey.AsSpan(i * 4), state[i]);
                BinaryPrimitives.WriteUInt32LittleEndian(_subkey.AsSpan(16 + i * 4), state[12 + i]);
            }
            state.Clear();
        }

        public void Seal(ulong nonceSuffix, ReadOnlySpan<byte> aad, ReadOnlySpan<byte> plaintext,
            Span<byte> ciphertext, Span<byte> tag)
        {
            Transform(nonceSuffix, plaintext, ciphertext);
            Authenticate(nonceSuffix, aad, ciphertext, tag);
        }

        public bool Open(ulong nonceSuffix, ReadOnlySpan<byte> aad, ReadOnlySpan<byte> ciphertext,
            ReadOnlySpan<byte> tag, Span<byte> plaintext)
        {
            Span<byte> expected = stackalloc byte[16];
            Authenticate(nonceSuffix, aad, ciphertext, expected);
            bool valid = CryptographicOperations.FixedTimeEquals(expected, tag);
            CryptographicOperations.ZeroMemory(expected);
            if (valid) Transform(nonceSuffix, ciphertext, plaintext);
            return valid;
        }

        public void Dispose() => CryptographicOperations.ZeroMemory(_subkey);

        private void Authenticate(ulong nonceSuffix, ReadOnlySpan<byte> aad, ReadOnlySpan<byte> ciphertext,
            Span<byte> tag)
        {
            Span<byte> block = stackalloc byte[64];
            GenerateBlock(nonceSuffix, 0, block);
            var mac = new Poly1305(block);
            mac.AppendPadded(aad);
            mac.AppendPadded(ciphertext);
            BinaryPrimitives.WriteUInt64LittleEndian(block, (ulong)aad.Length);
            BinaryPrimitives.WriteUInt64LittleEndian(block.Slice(8), (ulong)ciphertext.Length);
            mac.AppendBlock(block);
            mac.Finish(tag);
            CryptographicOperations.ZeroMemory(block);
        }

        private void Transform(ulong nonceSuffix, ReadOnlySpan<byte> input, Span<byte> output)
        {
            Span<byte> block = stackalloc byte[64];
            uint counter = 1;
            while (!input.IsEmpty)
            {
                GenerateBlock(nonceSuffix, counter++, block);
                int count = Math.Min(block.Length, input.Length);
                for (int i = 0; i < count; i++) output[i] = (byte)(input[i] ^ block[i]);
                input = input.Slice(count);
                output = output.Slice(count);
            }
            CryptographicOperations.ZeroMemory(block);
        }

        private void GenerateBlock(ulong nonceSuffix, uint counter, Span<byte> block)
        {
            Span<uint> state = stackalloc uint[16];
            Initialize(state, _subkey);
            state[12] = counter;
            state[13] = 0;
            state[14] = unchecked((uint)nonceSuffix);
            state[15] = (uint)(nonceSuffix >> 32);
            Span<uint> working = stackalloc uint[16];
            state.CopyTo(working);
            Permute(working);
            for (int i = 0; i < 16; i++)
                BinaryPrimitives.WriteUInt32LittleEndian(block.Slice(i * 4), unchecked(state[i] + working[i]));
            state.Clear();
            working.Clear();
        }

        private static void Initialize(Span<uint> state, ReadOnlySpan<byte> key)
        {
            state[0] = 0x61707865;
            state[1] = 0x3320646e;
            state[2] = 0x79622d32;
            state[3] = 0x6b206574;
            for (int i = 0; i < 8; i++)
                state[4 + i] = BinaryPrimitives.ReadUInt32LittleEndian(key.Slice(i * 4));
        }

        private static void Permute(Span<uint> state)
        {
            for (int i = 0; i < 10; i++)
            {
                QuarterRound(ref state[0], ref state[4], ref state[8], ref state[12]);
                QuarterRound(ref state[1], ref state[5], ref state[9], ref state[13]);
                QuarterRound(ref state[2], ref state[6], ref state[10], ref state[14]);
                QuarterRound(ref state[3], ref state[7], ref state[11], ref state[15]);
                QuarterRound(ref state[0], ref state[5], ref state[10], ref state[15]);
                QuarterRound(ref state[1], ref state[6], ref state[11], ref state[12]);
                QuarterRound(ref state[2], ref state[7], ref state[8], ref state[13]);
                QuarterRound(ref state[3], ref state[4], ref state[9], ref state[14]);
            }
        }

        private static void QuarterRound(ref uint a, ref uint b, ref uint c, ref uint d)
        {
            unchecked
            {
                a += b;
                d = RotateLeft(d ^ a, 16);
                c += d;
                b = RotateLeft(b ^ c, 12);
                a += b;
                d = RotateLeft(d ^ a, 8);
                c += d;
                b = RotateLeft(b ^ c, 7);
            }
        }

        private static uint RotateLeft(uint value, int bits) => (value << bits) | (value >> (32 - bits));
    }
}
