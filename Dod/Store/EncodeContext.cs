using ECSave.Codec;
using ECSave.Codec.Store;
using Unity.Collections;

namespace ECSave.Dod.Store
{
    /// <summary>Value ranges for one S6 section. BufferScope owns the arrays through job completion.</summary>
    internal struct EncodeContext
    {
        public TypeDescriptor Type;
        public NativeArray<byte> Source;
        public int SourceByteOffset;
        public int SourceRowCount;
        public NativeArray<byte> Destination;
        public int DestinationByteOffset;

        // Empty means identity order. Buffer spans store a start and length per output row.
        public NativeArray<int> SourceRows;
        public bool SourceRowsAreBufferSpans;
        public EntityIdMap EntityIds;
        public ErrorWriter Errors;
    }
}
