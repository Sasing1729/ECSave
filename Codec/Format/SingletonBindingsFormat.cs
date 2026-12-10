namespace ECSave.Codec.Format
{
    internal static unsafe class SingletonBindingsFormat
    {
        internal const int HeaderSize = sizeof(uint);
        internal const int GroupHeaderSize = 2 * sizeof(uint) + 2 * sizeof(ulong);
        internal const int TypeKeySize = sizeof(ulong);

        internal static void WriteHeader(byte* payload, uint groupCount) =>
            CanonicalFormat.WriteU32(payload, groupCount);

        internal static void WriteGroupHeader(byte* group, uint entityIndex, uint typeCount, in Bytes16 signature)
        {
            CanonicalFormat.WriteU32(group, entityIndex);
            CanonicalFormat.WriteU32(group + sizeof(uint), typeCount);
            CanonicalFormat.WriteU64(group + 2 * sizeof(uint), signature.Low);
            CanonicalFormat.WriteU64(group + 2 * sizeof(uint) + sizeof(ulong), signature.High);
        }

        internal static bool TryReadHeader(byte* payload, int length, out uint groupCount)
        {
            groupCount = length >= HeaderSize ? CanonicalFormat.ReadU32(payload) : 0;
            return groupCount > 0 && groupCount * (long)(GroupHeaderSize + TypeKeySize) <= length - HeaderSize;
        }

        internal static bool TryReadGroup(byte* payload, int length, ref int cursor,
            out uint entityIndex, out uint typeCount, out int keysOffset, out Bytes16 signature)
        {
            entityIndex = 0;
            typeCount = 0;
            keysOffset = 0;
            signature = default;
            if (cursor < HeaderSize || cursor > length - GroupHeaderSize) return false;
            entityIndex = CanonicalFormat.ReadU32(payload + cursor);
            typeCount = CanonicalFormat.ReadU32(payload + cursor + sizeof(uint));
            keysOffset = cursor + GroupHeaderSize;
            long groupEnd = keysOffset + typeCount * (long)TypeKeySize;
            if (typeCount == 0 || groupEnd > length) return false;
            signature = new Bytes16(CanonicalFormat.ReadU64(payload + cursor + 2 * sizeof(uint)),
                CanonicalFormat.ReadU64(payload + cursor + 2 * sizeof(uint) + sizeof(ulong)));
            cursor = (int)groupEnd;
            return true;
        }
    }
}
