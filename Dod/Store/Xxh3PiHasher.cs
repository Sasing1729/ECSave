using Unity.Collections;

namespace ECSave.Dod.Store
{
    internal unsafe struct Xxh3PiHasher : IPiHasher
    {
        public void Hash128(byte* data, int length, out ulong low, out ulong high)
        {
            var h = xxHash3.Hash128(data, length);
            low = ((ulong)h.y << 32) | h.x;
            high = ((ulong)h.w << 32) | h.z;
        }
    }
}
