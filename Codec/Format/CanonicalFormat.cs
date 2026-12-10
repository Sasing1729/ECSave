namespace ECSave.Codec.Format
{
    /// <summary>
    /// 正準形式の基本型の読み書き（リトルエンディアン、パディングなし）。永続形式の唯一の実装（5.6・2.6 節）。
    /// Burst 互換：静的・unsafe・確保なし・例外なし。ホストのエンディアンに依存しない（1 バイトずつ組み立てる）。
    /// </summary>
    public static unsafe class CanonicalFormat
    {
        public static void WriteBool(byte* d, bool v) { d[0] = v ? (byte)1 : (byte)0; }
        public static void WriteU8(byte* d, byte v) { d[0] = v; }
        public static void WriteI8(byte* d, sbyte v) { d[0] = unchecked((byte)v); }
        public static void WriteU16(byte* d, ushort v) { d[0] = (byte)v; d[1] = (byte)(v >> 8); }
        public static void WriteI16(byte* d, short v) { WriteU16(d, unchecked((ushort)v)); }
        public static void WriteU32(byte* d, uint v)
        {
            d[0] = (byte)v; d[1] = (byte)(v >> 8); d[2] = (byte)(v >> 16); d[3] = (byte)(v >> 24);
        }
        public static void WriteI32(byte* d, int v) { WriteU32(d, unchecked((uint)v)); }
        public static void WriteU64(byte* d, ulong v)
        {
            WriteU32(d, (uint)v); WriteU32(d + 4, (uint)(v >> 32));
        }
        public static void WriteI64(byte* d, long v) { WriteU64(d, unchecked((ulong)v)); }
        /// <summary>IEEE 754 のビット列をそのまま書く（NaN のペイロードも保つ）。</summary>
        public static void WriteF32(byte* d, float v) { WriteU32(d, *(uint*)&v); }
        public static void WriteF64(byte* d, double v) { WriteU64(d, *(ulong*)&v); }
        /// <summary>UTF-16 の 2 バイト。</summary>
        public static void WriteChar(byte* d, char v) { WriteU16(d, v); }

        public static bool ReadBool(byte* s) { return s[0] != 0; }          // 0 以外は true
        public static byte ReadU8(byte* s) { return s[0]; }
        public static sbyte ReadI8(byte* s) { return unchecked((sbyte)s[0]); }
        public static ushort ReadU16(byte* s) { return (ushort)(s[0] | (s[1] << 8)); }
        public static short ReadI16(byte* s) { return unchecked((short)ReadU16(s)); }
        public static uint ReadU32(byte* s)
        {
            return (uint)s[0] | ((uint)s[1] << 8) | ((uint)s[2] << 16) | ((uint)s[3] << 24);
        }
        public static int ReadI32(byte* s) { return unchecked((int)ReadU32(s)); }
        public static ulong ReadU64(byte* s) { return ReadU32(s) | ((ulong)ReadU32(s + 4) << 32); }
        public static long ReadI64(byte* s) { return unchecked((long)ReadU64(s)); }
        public static float ReadF32(byte* s) { uint u = ReadU32(s); return *(float*)&u; }
        public static double ReadF64(byte* s) { ulong u = ReadU64(s); return *(double*)&u; }
        public static char ReadChar(byte* s) { return (char)ReadU16(s); }

        public static void CopyBlock(byte* d, byte* s, int size)
        {
            for (int i = 0; i < size; i++) d[i] = s[i];
        }

        public static void ZeroFill(byte* d, int size)
        {
            for (int i = 0; i < size; i++) d[i] = 0;
        }
    }
}
