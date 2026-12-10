namespace ECSave.Codec.Format
{
    /// <summary>
    /// FixedList の正準形式：長さ（ushort）+ 容量分の要素領域。ヘッダ（長さ）だけを扱い、要素の符号化は生成コードが行う。
    /// 修復はない（正規化のみ。E-32 3.1.2）。
    /// </summary>
    public static unsafe class FixedListFormat
    {
        public static int CanonicalSize(int capacity, int elementCanonicalSize) { return 2 + capacity * elementCanonicalSize; }

        public static FixedResult WriteListHeader(int length, int capacity, byte* destination)
        {
            if (capacity < 0 || capacity > ushort.MaxValue || length < 0 || length > capacity) return FixedResult.Invalid;
            CanonicalFormat.WriteU16(destination, (ushort)length);
            return FixedResult.Ok;
        }

        public static FixedResult ReadListHeader(byte* source, int capacity, out int length)
        {
            length = 0;
            if (capacity < 0 || capacity > ushort.MaxValue) return FixedResult.Invalid;
            int len = CanonicalFormat.ReadU16(source);
            if (len > capacity) return FixedResult.Invalid;
            length = len;
            return FixedResult.Ok;
        }

        public static FixedResult ValidateAndNormalize(byte* list, int capacity, int elementSize, out int length)
        {
            length = 0;
            if (elementSize <= 0 || (long)capacity * elementSize > int.MaxValue - sizeof(ushort))
                return FixedResult.Invalid;
            var result = ReadListHeader(list, capacity, out length);
            if (result != FixedResult.Ok) return result;
            CanonicalFormat.ZeroFill(list + sizeof(ushort) + length * elementSize, (capacity - length) * elementSize);
            return result;
        }
    }
}
