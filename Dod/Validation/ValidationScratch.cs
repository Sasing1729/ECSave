using Unity.Collections;

namespace ECSave.Dod.Validation
{
    /// <summary>Caller-owned, size-checked scratch for entity table and chunk membership checks.</summary>
    internal struct ValidationScratch
    {
        public NativeArray<byte> EntityBits;
        public NativeArray<byte> MembershipBits;
    }
}
