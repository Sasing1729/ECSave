using System;

namespace ECSave
{
    /// <summary>16 バイト値（SchemaHash など）。先頭 8 バイトを Low、次の 8 バイトを High（リトルエンディアン）とする。</summary>
    public struct Bytes16 : IEquatable<Bytes16>
    {
        public ulong Low, High;

        public Bytes16(ulong low, ulong high) { Low = low; High = high; }

        /// <summary>16 バイトの配列から作る（先頭 8 バイト = Low、次の 8 バイト = High、リトルエンディアン）。</summary>
        public static Bytes16 FromBytes(byte[] bytes)
        {
            if (bytes == null) throw new ArgumentNullException(nameof(bytes));
            if (bytes.Length != 16) throw new ArgumentException("length must be 16", nameof(bytes));
            ulong lo = 0, hi = 0;
            for (int i = 7; i >= 0; i--) { lo = (lo << 8) | bytes[i]; hi = (hi << 8) | bytes[8 + i]; }
            return new Bytes16(lo, hi);
        }

        public bool Equals(Bytes16 other) => Low == other.Low && High == other.High;
        public override bool Equals(object obj) => obj is Bytes16 b && Equals(b);
        public override int GetHashCode() => unchecked((Low.GetHashCode() * 397) ^ High.GetHashCode());
        public static bool operator ==(Bytes16 a, Bytes16 b) => a.Equals(b);
        public static bool operator !=(Bytes16 a, Bytes16 b) => !a.Equals(b);
    }
}
