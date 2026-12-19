using ECSave.Dod.Jobs;
using Unity.Collections;

namespace ECSave.Dod.Store
{
    internal struct BaseSourceEncodeInput
    {
        internal bool RequireInstanceScopedSubScenes;
        internal EntityTable Table;
    }

    internal struct SectionBytes
    {
        internal NativeArray<byte> Bytes;
        internal SaveSectionRange Range;
    }
}
