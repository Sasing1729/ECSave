using Unity.Collections;
using ECSave;

namespace ECSave.Dod.Validation
{
    /// <summary>Caller-owned, size-checked scratch for entity table and chunk membership checks.</summary>
    internal struct ValidationScratch
    {
        public NativeArray<StoredPersistentId> PiKeys;
        public NativeArray<byte> EntityBits;
        public NativeArray<byte> MembershipBits;
        public NativeArray<byte> ChecksumBytes;
    }
}
