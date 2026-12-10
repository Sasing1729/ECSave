using System.ComponentModel;

namespace ECSave
{
    [EditorBrowsable(EditorBrowsableState.Never)]
    public unsafe struct SectionArgs
    {
        internal int TypeIndex;
        internal int SectionIndex;
        internal int Count;
        internal void* Context;

        internal SectionWorkArguments WorkArguments => new SectionWorkArguments
        {
            TypeIndex = TypeIndex,
            SectionIndex = SectionIndex,
            Count = Count,
            Context = Context
        };
    }
}
