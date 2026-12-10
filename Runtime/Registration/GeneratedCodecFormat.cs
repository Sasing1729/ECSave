using Unity.Collections;
using StoredFormat = ECSave.Codec.Format;

namespace ECSave.Registration.GeneratedCodec.Format
{
    public static unsafe class CanonicalFormat
    {
        public static void WriteBool(byte* d, bool v) => StoredFormat.CanonicalFormat.WriteBool(d, v);
        public static void WriteU8(byte* d, byte v) => StoredFormat.CanonicalFormat.WriteU8(d, v);
        public static void WriteI8(byte* d, sbyte v) => StoredFormat.CanonicalFormat.WriteI8(d, v);
        public static void WriteU16(byte* d, ushort v) => StoredFormat.CanonicalFormat.WriteU16(d, v);
        public static void WriteI16(byte* d, short v) => StoredFormat.CanonicalFormat.WriteI16(d, v);
        public static void WriteU32(byte* d, uint v) => StoredFormat.CanonicalFormat.WriteU32(d, v);
        public static void WriteI32(byte* d, int v) => StoredFormat.CanonicalFormat.WriteI32(d, v);
        public static void WriteU64(byte* d, ulong v) => StoredFormat.CanonicalFormat.WriteU64(d, v);
        public static void WriteI64(byte* d, long v) => StoredFormat.CanonicalFormat.WriteI64(d, v);
        public static void WriteF32(byte* d, float v) => StoredFormat.CanonicalFormat.WriteF32(d, v);
        public static void WriteF64(byte* d, double v) => StoredFormat.CanonicalFormat.WriteF64(d, v);
        public static void WriteChar(byte* d, char v) => StoredFormat.CanonicalFormat.WriteChar(d, v);
        public static bool ReadBool(byte* s) => StoredFormat.CanonicalFormat.ReadBool(s);
        public static byte ReadU8(byte* s) => StoredFormat.CanonicalFormat.ReadU8(s);
        public static sbyte ReadI8(byte* s) => StoredFormat.CanonicalFormat.ReadI8(s);
        public static ushort ReadU16(byte* s) => StoredFormat.CanonicalFormat.ReadU16(s);
        public static short ReadI16(byte* s) => StoredFormat.CanonicalFormat.ReadI16(s);
        public static uint ReadU32(byte* s) => StoredFormat.CanonicalFormat.ReadU32(s);
        public static int ReadI32(byte* s) => StoredFormat.CanonicalFormat.ReadI32(s);
        public static ulong ReadU64(byte* s) => StoredFormat.CanonicalFormat.ReadU64(s);
        public static long ReadI64(byte* s) => StoredFormat.CanonicalFormat.ReadI64(s);
        public static float ReadF32(byte* s) => StoredFormat.CanonicalFormat.ReadF32(s);
        public static double ReadF64(byte* s) => StoredFormat.CanonicalFormat.ReadF64(s);
        public static char ReadChar(byte* s) => StoredFormat.CanonicalFormat.ReadChar(s);
        public static void CopyBlock(byte* d, byte* s, int size) => StoredFormat.CanonicalFormat.CopyBlock(d, s, size);
        public static void ZeroFill(byte* d, int size) => StoredFormat.CanonicalFormat.ZeroFill(d, size);
    }

    public enum FixedResult : byte
    {
        Ok = (byte)StoredFormat.FixedResult.Ok,
        Invalid = (byte)StoredFormat.FixedResult.Invalid,
        Repaired = (byte)StoredFormat.FixedResult.Repaired
    }

    public static unsafe class FixedStringFormat
    {
        public static FixedResult WriteFixedString<T>(in T value, byte* destination)
            where T : unmanaged, INativeList<byte>, IUTF8Bytes =>
            (FixedResult)StoredFormat.FixedStringFormat.WriteFixedString(in value, destination);

        public static FixedResult ReadFixedString<T>(byte* source, FixedTypeRepairMode mode, out T value)
            where T : unmanaged, INativeList<byte>, IUTF8Bytes =>
            (FixedResult)StoredFormat.FixedStringFormat.ReadFixedString(source, (FixedValueRepairPolicy)mode, out value);
    }

    public static unsafe class FixedUtf8
    {
        public static FixedResult ValidateAndNormalize(byte* field, int capacity, FixedTypeRepairMode mode) =>
            (FixedResult)StoredFormat.FixedUtf8.ValidateAndNormalize(field, capacity, (FixedValueRepairPolicy)mode);
    }

    public static unsafe class FixedListFormat
    {
        public static FixedResult WriteListHeader(int length, int capacity, byte* destination) =>
            (FixedResult)StoredFormat.FixedListFormat.WriteListHeader(length, capacity, destination);
        public static FixedResult ReadListHeader(byte* source, int capacity, out int length) =>
            (FixedResult)StoredFormat.FixedListFormat.ReadListHeader(source, capacity, out length);
        public static FixedResult ValidateAndNormalize(byte* list, int capacity, int elementSize, out int length) =>
            (FixedResult)StoredFormat.FixedListFormat.ValidateAndNormalize(list, capacity, elementSize, out length);
    }
}
