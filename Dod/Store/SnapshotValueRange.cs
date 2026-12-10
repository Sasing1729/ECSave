namespace ECSave.Dod.Store
{
    internal static class SnapshotValueRange
    {
        internal static bool TryReserve(ref int usedBytes, int count, int stride, int alignment,
            out int offset, out int length)
        {
            offset = 0;
            length = 0;
            if (usedBytes < 0 || count < 0 || stride < 0 || alignment <= 0) return false;

            long byteLength = (long)count * stride;
            long start = byteLength == 0 ? usedBytes : (((long)usedBytes + alignment - 1) / alignment) * alignment;
            long end = start + byteLength;
            if (end > int.MaxValue) return false;

            offset = (int)start;
            length = (int)byteLength;
            usedBytes = (int)end;
            return true;
        }
    }
}
