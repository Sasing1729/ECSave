using System;

namespace ECSave.Schema
{
    /// <summary>FIPS 180-4 SHA-256 の自前実装（ADR-033）。netstandard2.0 互換（Span 不使用）。</summary>
    internal static class Sha256
    {
        private static readonly uint[] K =
        {
            0x428a2f98, 0x71374491, 0xb5c0fbcf, 0xe9b5dba5, 0x3956c25b, 0x59f111f1, 0x923f82a4, 0xab1c5ed5,
            0xd807aa98, 0x12835b01, 0x243185be, 0x550c7dc3, 0x72be5d74, 0x80deb1fe, 0x9bdc06a7, 0xc19bf174,
            0xe49b69c1, 0xefbe4786, 0x0fc19dc6, 0x240ca1cc, 0x2de92c6f, 0x4a7484aa, 0x5cb0a9dc, 0x76f988da,
            0x983e5152, 0xa831c66d, 0xb00327c8, 0xbf597fc7, 0xc6e00bf3, 0xd5a79147, 0x06ca6351, 0x14292967,
            0x27b70a85, 0x2e1b2138, 0x4d2c6dfc, 0x53380d13, 0x650a7354, 0x766a0abb, 0x81c2c92e, 0x92722c85,
            0xa2bfe8a1, 0xa81a664b, 0xc24b8b70, 0xc76c51a3, 0xd192e819, 0xd6990624, 0xf40e3585, 0x106aa070,
            0x19a4c116, 0x1e376c08, 0x2748774c, 0x34b0bcb5, 0x391c0cb3, 0x4ed8aa4a, 0x5b9cca4f, 0x682e6ff3,
            0x748f82ee, 0x78a5636f, 0x84c87814, 0x8cc70208, 0x90befffa, 0xa4506ceb, 0xbef9a3f7, 0xc67178f2,
        };

        public static byte[] Hash(byte[] data)
        {
            if (data == null) throw new ArgumentNullException(nameof(data));
            return Hash(data, 0, data.Length);
        }

        public static byte[] Hash(byte[] data, int offset, int count)
        {
            if (data == null) throw new ArgumentNullException(nameof(data));
            if (offset < 0 || count < 0 || offset > data.Length - count) throw new ArgumentOutOfRangeException();

            uint h0 = 0x6a09e667, h1 = 0xbb67ae85, h2 = 0x3c6ef372, h3 = 0xa54ff53a,
                 h4 = 0x510e527f, h5 = 0x9b05688c, h6 = 0x1f83d9ab, h7 = 0x5be0cd19;
            var w = new uint[64];

            int full = count / 64;
            for (int b = 0; b < full; b++)
                Block(data, offset + b * 64, w, ref h0, ref h1, ref h2, ref h3, ref h4, ref h5, ref h6, ref h7);

            int rem = count - full * 64;
            int tailLen = rem + 1 + 8 <= 64 ? 64 : 128;
            var tail = new byte[tailLen];
            Buffer.BlockCopy(data, offset + full * 64, tail, 0, rem);
            tail[rem] = 0x80;
            ulong bitLen = (ulong)count * 8UL;
            for (int i = 0; i < 8; i++) tail[tailLen - 1 - i] = (byte)(bitLen >> (8 * i));
            for (int o = 0; o < tailLen; o += 64)
                Block(tail, o, w, ref h0, ref h1, ref h2, ref h3, ref h4, ref h5, ref h6, ref h7);

            var result = new byte[32];
            Put(result, 0, h0); Put(result, 4, h1); Put(result, 8, h2); Put(result, 12, h3);
            Put(result, 16, h4); Put(result, 20, h5); Put(result, 24, h6); Put(result, 28, h7);
            return result;
        }

        private static void Put(byte[] d, int o, uint v)
        {
            d[o] = (byte)(v >> 24); d[o + 1] = (byte)(v >> 16); d[o + 2] = (byte)(v >> 8); d[o + 3] = (byte)v;
        }

        private static uint Rotr(uint x, int n) => (x >> n) | (x << (32 - n));

        private static void Block(byte[] p, int o, uint[] w,
            ref uint h0, ref uint h1, ref uint h2, ref uint h3, ref uint h4, ref uint h5, ref uint h6, ref uint h7)
        {
            for (int i = 0; i < 16; i++)
                w[i] = (uint)p[o + 4 * i] << 24 | (uint)p[o + 4 * i + 1] << 16 | (uint)p[o + 4 * i + 2] << 8 | p[o + 4 * i + 3];
            for (int i = 16; i < 64; i++)
            {
                uint s0 = Rotr(w[i - 15], 7) ^ Rotr(w[i - 15], 18) ^ (w[i - 15] >> 3);
                uint s1 = Rotr(w[i - 2], 17) ^ Rotr(w[i - 2], 19) ^ (w[i - 2] >> 10);
                w[i] = unchecked(w[i - 16] + s0 + w[i - 7] + s1);
            }
            uint a = h0, b = h1, c = h2, d = h3, e = h4, f = h5, g = h6, h = h7;
            for (int i = 0; i < 64; i++)
            {
                uint S1 = Rotr(e, 6) ^ Rotr(e, 11) ^ Rotr(e, 25);
                uint ch = (e & f) ^ (~e & g);
                uint t1 = unchecked(h + S1 + ch + K[i] + w[i]);
                uint S0 = Rotr(a, 2) ^ Rotr(a, 13) ^ Rotr(a, 22);
                uint maj = (a & b) ^ (a & c) ^ (b & c);
                uint t2 = unchecked(S0 + maj);
                h = g; g = f; f = e; e = unchecked(d + t1); d = c; c = b; b = a; a = unchecked(t1 + t2);
            }
            unchecked { h0 += a; h1 += b; h2 += c; h3 += d; h4 += e; h5 += f; h6 += g; h7 += h; }
        }
    }
}
