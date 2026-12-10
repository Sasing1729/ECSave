using ECSave;

namespace ECSave.Dod.Validation
{
    /// <summary>Validated byte range and common metadata for one SaveData section.</summary>
    internal struct SectionEntry
    {
        public ushort Kind;
        public int FrameOffset;
        public int PayloadOffset;
        public int Length;
        public ulong TypeKey;
        public Bytes16 SchemaHash;
        public byte Flags;
        public ushort RefFieldCount;
        public uint Count;
        public uint ElementSize;
        public uint TotalElementCount;
        public uint ValueCount;
        public uint SubSceneCount;
        public uint SourceCount;
        public uint DeltaCount;
        public uint TotalRemovedCount;
        public int SubScenesOffset;
        public bool InstanceScopedSubScenes;
        public int SourcesOffset;
        public int DeltaEntriesOffset;
        public int RemovedCountsOffset;
        public int RemovedTypeKeysOffset;
        public int LoadedSectionEndsOffset;
        public int LoadedSectionIndicesOffset;
        public int DeltaSectionIndicesOffset;
        public uint LoadedSectionCount;
        public int RefOffsetsOffset;
        public int EntityIndicesOffset;
        public int EnableBitsOffset;
        public int ElementCountsOffset;
        public int ValuesOffset;
    }
}
