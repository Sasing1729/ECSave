using Unity.Collections;

namespace ECSave.Codec.Format
{
    public unsafe struct Xxh3Hasher : IHash64
    {
        public ulong Hash(byte* data, long length)
        {
            var h = xxHash3.Hash64(data, length);
            return ((ulong)h.y << 32) | h.x;
        }
    }
}
