using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using ECSave;

namespace ECSave.Dod.Store
{
    /// <summary>
    /// One type's ranges in SnapshotData's flat buffers. Unused ranges have count zero;
    /// this table deliberately contains no nested NativeContainers.
    /// </summary>
    internal struct TypeSnapshot
    {
        public int TypeIndex;
        public TypeKind Kind;

        public int EntityOffset;
        public int EntityCount;

        // Range in SnapshotData.Values for Component, SharedComponent, or Chunk Component.
        public int ValueByteOffset;
        public int ValueByteLength;
        public int ValueCount;

        public int EnableBitsOffset;
        public int EnableBitsLength;
        public int EnableStateOffset;
        public int EnableStateCount;

        // Buffer: one range per entity and a contiguous element byte range.
        public int BufferRangeOffset;
        public int BufferElementByteOffset;
        public int BufferElementByteLength;

        // SharedComponent: entity-to-value ids and the corresponding ECS shared indices.
        public int SharedValueIdOffset;
        public int SharedIndexOffset;
        public int SharedValueCount;

        // Chunk Component: one value/member range per group and a contiguous member range.
        public int ChunkGroupMemberRangeOffset;
        public int ChunkGroupCount;
        public int ChunkEntityOffset;
        public int ChunkEntityCount;

        // FilterMatch staging: matching entities are captured in S2, then translated
        // to EntityTable order in S5. The entity range is temporary; bits are encoded.
        public int FilterMatchEntityOffset;
        public int FilterMatchEntityCount;
        public int FilterMatchBitsOffset;
        public int FilterMatchBitsLength;
        public int FilterMatchBitCount;
    }

    /// <summary>
    /// Captured, read-only result buffers. All arrays are owned and disposed by the caller
    /// (BufferScope for internal Save, SnapshotHandle for the public snapshot API).
    /// </summary>
    internal struct SnapshotData
    {
        public NativeArray<TypeSnapshot> Types;
        public int TypeCount;

        public NativeArray<Entity> Entities;
        // Component rows, Buffer elements, and shared/chunk group values share this flat pool.
        public NativeArray<byte> Values;
        public NativeArray<byte> EnableBits;
        public NativeArray<int2> BufferRanges;
        public NativeArray<int> SharedValueIds;
        public NativeArray<int> SharedIndices;
        public NativeArray<int2> ChunkGroupMemberRanges;
        public NativeArray<Entity> ChunkEntities;
        public NativeArray<Entity> FilterMatchEntities;
        public NativeArray<byte> FilterMatchBits;
    }

    /// <summary>Temporary per-query counts and prefix sums. Release after capture completes.</summary>
    internal struct CaptureScratch
    {
        public NativeArray<int> ChunkCounts;
        public NativeArray<int> ChunkOffsets;

        // Populated for Buffer types; empty for other type kinds.
        public NativeArray<int> ChunkElementCounts;
        public NativeArray<int> ChunkElementOffsets;

        // One byte per captured entity while chunk jobs run. A later packing job converts
        // this row-oriented scratch into the compact EnableBits representation.
        public NativeArray<byte> EnableStates;

        // Actual capture totals, written once per unfiltered chunk and checked after completion.
        public NativeArray<int> CapturedChunkCounts;
        public NativeArray<int> CapturedChunkElementCounts;
    }
}
