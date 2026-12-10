using System;
using System.Buffers.Binary;
using System.Security.Cryptography;

namespace ECSave
{
    internal struct Poly1305
    {
        private const uint LimbMask = 0x3ffffff;
        private readonly uint _r0, _r1, _r2, _r3, _r4;
        private readonly uint _r1Times5, _r2Times5, _r3Times5, _r4Times5;
        private readonly uint _pad0, _pad1, _pad2, _pad3;
        private uint _h0, _h1, _h2, _h3, _h4;

        internal Poly1305(ReadOnlySpan<byte> key) : this()
        {
            // Clamp r (RFC 8439 §2.5) in five 26-bit limbs.
            _r0 = ReadWord(key, 0) & LimbMask;
            _r1 = (ReadWord(key, 3) >> 2) & 0x3ffff03;
            _r2 = (ReadWord(key, 6) >> 4) & 0x3ffc0ff;
            _r3 = (ReadWord(key, 9) >> 6) & 0x3f03fff;
            _r4 = (ReadWord(key, 12) >> 8) & 0x00fffff;
            _r1Times5 = _r1 * 5;
            _r2Times5 = _r2 * 5;
            _r3Times5 = _r3 * 5;
            _r4Times5 = _r4 * 5;
            _pad0 = ReadWord(key, 16);
            _pad1 = ReadWord(key, 20);
            _pad2 = ReadWord(key, 24);
            _pad3 = ReadWord(key, 28);
        }

        internal void AppendPadded(ReadOnlySpan<byte> bytes)
        {
            while (bytes.Length >= 16)
            {
                AppendBlock(bytes);
                bytes = bytes.Slice(16);
            }
            if (bytes.IsEmpty) return;

            Span<byte> last = stackalloc byte[16];
            last.Clear();
            bytes.CopyTo(last);
            AppendBlock(last);
            CryptographicOperations.ZeroMemory(last);
        }

        internal void AppendBlock(ReadOnlySpan<byte> block)
        {
            _h0 += ReadWord(block, 0) & LimbMask;
            _h1 += (ReadWord(block, 3) >> 2) & LimbMask;
            _h2 += (ReadWord(block, 6) >> 4) & LimbMask;
            _h3 += (ReadWord(block, 9) >> 6) & LimbMask;
            _h4 += (ReadWord(block, 12) >> 8) | (1u << 24);

            // A carry across bit 130 folds back as 5 modulo 2^130 - 5.
            ulong d0 = (ulong)_h0 * _r0 + (ulong)_h1 * _r4Times5 + (ulong)_h2 * _r3Times5 + (ulong)_h3 * _r2Times5 + (ulong)_h4 * _r1Times5;
            ulong d1 = (ulong)_h0 * _r1 + (ulong)_h1 * _r0 + (ulong)_h2 * _r4Times5 + (ulong)_h3 * _r3Times5 + (ulong)_h4 * _r2Times5;
            ulong d2 = (ulong)_h0 * _r2 + (ulong)_h1 * _r1 + (ulong)_h2 * _r0 + (ulong)_h3 * _r4Times5 + (ulong)_h4 * _r3Times5;
            ulong d3 = (ulong)_h0 * _r3 + (ulong)_h1 * _r2 + (ulong)_h2 * _r1 + (ulong)_h3 * _r0 + (ulong)_h4 * _r4Times5;
            ulong d4 = (ulong)_h0 * _r4 + (ulong)_h1 * _r3 + (ulong)_h2 * _r2 + (ulong)_h3 * _r1 + (ulong)_h4 * _r0;

            _h0 = (uint)(d0 & LimbMask);
            d1 += d0 >> 26;
            _h1 = (uint)(d1 & LimbMask);
            d2 += d1 >> 26;
            _h2 = (uint)(d2 & LimbMask);
            d3 += d2 >> 26;
            _h3 = (uint)(d3 & LimbMask);
            d4 += d3 >> 26;
            _h4 = (uint)(d4 & LimbMask);
            _h0 += (uint)(d4 >> 26) * 5;
            Carry(ref _h0, ref _h1);
        }

        internal void Finish(Span<byte> tag)
        {
            unchecked
            {
                Carry(ref _h1, ref _h2);
                Carry(ref _h2, ref _h3);
                Carry(ref _h3, ref _h4);
                _h0 += (_h4 >> 26) * 5;
                _h4 &= LimbMask;
                Carry(ref _h0, ref _h1);

                uint g0 = _h0 + 5, g1 = _h1, g2 = _h2, g3 = _h3, g4 = _h4;
                Carry(ref g0, ref g1);
                Carry(ref g1, ref g2);
                Carry(ref g2, ref g3);
                Carry(ref g3, ref g4);
                g4 -= 1u << 26;
                uint reducedMask = (g4 >> 31) - 1;
                _h0 = (_h0 & ~reducedMask) | (g0 & reducedMask);
                _h1 = (_h1 & ~reducedMask) | (g1 & reducedMask);
                _h2 = (_h2 & ~reducedMask) | (g2 & reducedMask);
                _h3 = (_h3 & ~reducedMask) | (g3 & reducedMask);
                _h4 = (_h4 & ~reducedMask) | (g4 & reducedMask);

                ulong word = (ulong)(_h0 | (_h1 << 26)) + _pad0;
                BinaryPrimitives.WriteUInt32LittleEndian(tag, (uint)word);
                word = (ulong)((_h1 >> 6) | (_h2 << 20)) + _pad1 + (word >> 32);
                BinaryPrimitives.WriteUInt32LittleEndian(tag.Slice(4), (uint)word);
                word = (ulong)((_h2 >> 12) | (_h3 << 14)) + _pad2 + (word >> 32);
                BinaryPrimitives.WriteUInt32LittleEndian(tag.Slice(8), (uint)word);
                word = (ulong)((_h3 >> 18) | (_h4 << 8)) + _pad3 + (word >> 32);
                BinaryPrimitives.WriteUInt32LittleEndian(tag.Slice(12), (uint)word);
            }
            this = default;
        }

        private static uint ReadWord(ReadOnlySpan<byte> bytes, int offset) =>
            BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(offset));

        private static void Carry(ref uint lower, ref uint upper)
        {
            upper += lower >> 26;
            lower &= LimbMask;
        }
    }
}
