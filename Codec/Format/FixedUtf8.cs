namespace ECSave.Codec.Format
{
    public enum FixedResult : byte { Ok = 0, Repaired = 1, Invalid = 2 }

    /// <summary>
    /// FixedString の正準形式（長さ ushort + Capacity バイト。未使用領域はゼロ）の中核。Unity 型に依存しない。
    /// 検査は Load（Read）だけで行い、Write は正規化のみ（5.3 節）。UTF-8 は厳密（過長符号・サロゲート・U+10FFFF 超は不正）。
    /// </summary>
    public static unsafe class FixedUtf8
    {
        public enum Utf8Check : byte { Valid = 0, IncompleteTail = 1, Invalid = 2 }

        /// <summary>
        /// UTF-8 を検査する。末尾が途中で切れた有効な接頭辞（最大 3 バイト）なら IncompleteTail とし、
        /// validLength にその先頭バイトの位置を返す。それ以外の不正は Invalid。
        /// </summary>
        public static Utf8Check Validate(byte* p, int length, out int validLength)
        {
            int i = 0;
            while (i < length)
            {
                byte b = p[i];
                if (b < 0x80) { i++; continue; }

                int need; byte lo = 0x80, hi = 0xBF;
                if (b >= 0xC2 && b <= 0xDF) need = 2;
                else if (b == 0xE0) { need = 3; lo = 0xA0; }
                else if (b == 0xED) { need = 3; hi = 0x9F; }
                else if (b >= 0xE1 && b <= 0xEF) need = 3;
                else if (b == 0xF0) { need = 4; lo = 0x90; }
                else if (b == 0xF4) { need = 4; hi = 0x8F; }
                else if (b >= 0xF1 && b <= 0xF3) need = 4;
                else { validLength = i; return Utf8Check.Invalid; }          // 80〜C1（継続バイト・過長）、F5〜FF

                int avail = length - i;
                int have = avail < need ? avail : need;
                for (int k = 1; k < have; k++)
                {
                    byte c = p[i + k];
                    byte l = k == 1 ? lo : (byte)0x80, h = k == 1 ? hi : (byte)0xBF;
                    if (c < l || c > h) { validLength = i; return Utf8Check.Invalid; }
                }
                if (avail < need) { validLength = i; return Utf8Check.IncompleteTail; }
                i += need;
            }
            validLength = length;
            return Utf8Check.Valid;
        }

        /// <summary>正規化して書く。length が容量を超える（または負）場合は Invalid（何も書かない）。UTF-8 は検査しない。</summary>
        public static FixedResult Write(byte* bytes, int length, int capacity, byte* destination)
        {
            if (capacity < 0 || capacity > ushort.MaxValue || length < 0 || length > capacity) return FixedResult.Invalid;
            CanonicalFormat.WriteU16(destination, (ushort)length);
            CanonicalFormat.CopyBlock(destination + 2, bytes, length);
            CanonicalFormat.ZeroFill(destination + 2 + length, capacity - length);
            return FixedResult.Ok;
        }

        /// <summary>
        /// 正準形式から読む。output は capacity バイト以上。成功・修復時は未使用領域をゼロにして書く。
        /// Invalid のときは output をゼロにし length = 0 とする。source の未使用領域の内容は無視する。
        /// </summary>
        public static FixedResult Read(byte* source, int capacity, FixedValueRepairPolicy mode, byte* output, out int length)
        {
            length = 0;
            if (capacity < 0 || capacity > ushort.MaxValue) return FixedResult.Invalid;
            CanonicalFormat.ZeroFill(output, capacity);
            var result = ValidateLength(source, capacity, mode, out length);
            if (result != FixedResult.Invalid)
                CanonicalFormat.CopyBlock(output, source + sizeof(ushort), length);
            return result;
        }

        public static FixedResult ValidateAndNormalize(byte* field, int capacity, FixedValueRepairPolicy mode)
        {
            var result = ValidateLength(field, capacity, mode, out int length);
            if (result == FixedResult.Invalid) return result;
            CanonicalFormat.WriteU16(field, (ushort)length);
            CanonicalFormat.ZeroFill(field + sizeof(ushort) + length, capacity - length);
            return result;
        }

        private static FixedResult ValidateLength(byte* source, int capacity, FixedValueRepairPolicy mode, out int length)
        {
            length = 0;
            if (capacity < 0 || capacity > ushort.MaxValue) return FixedResult.Invalid;
            int encodedLength = CanonicalFormat.ReadU16(source);
            if (encodedLength > capacity) return FixedResult.Invalid;
            switch (Validate(source + sizeof(ushort), encodedLength, out int validLength))
            {
                case Utf8Check.Valid:
                    length = encodedLength;
                    return FixedResult.Ok;
                case Utf8Check.IncompleteTail:
                    if (mode != FixedValueRepairPolicy.Repair) return FixedResult.Invalid;
                    length = validLength;
                    return FixedResult.Repaired;
                default:
                    return FixedResult.Invalid;
            }
        }
    }
}
