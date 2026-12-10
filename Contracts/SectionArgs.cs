namespace ECSave
{
    /// <summary>Opaque per-operation context passed to generated section schedulers.</summary>
    public unsafe struct SectionWorkArguments
    {
        public int TypeIndex;
        public int SectionIndex;
        public int Count;
        public void* Context;
    }
}
