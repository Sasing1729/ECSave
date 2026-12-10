using ECSave.Dod.Store;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace ECSave
{
    public readonly struct SnapshotChunkComponents<T> where T : unmanaged
    {
        public NativeArray<Entity>.ReadOnly Entities { get; }
        public NativeArray<T>.ReadOnly Values { get; }
        public NativeArray<int2>.ReadOnly MemberRanges { get; }

        private SnapshotChunkComponents(NativeArray<Entity>.ReadOnly entities, NativeArray<T>.ReadOnly values,
            NativeArray<int2>.ReadOnly memberRanges)
        {
            Entities = entities;
            Values = values;
            MemberRanges = memberRanges;
        }

        internal static SnapshotChunkComponents<T> FromSnapshot(in SnapshotData snapshot, in TypeSnapshot type)
        {
            if (type.Kind != TypeKind.ChunkComponent || type.ChunkGroupCount == 0) return default;
            var values = type.ValueByteLength == 0 ? default :
                snapshot.Values.GetSubArray(type.ValueByteOffset, type.ValueByteLength).Reinterpret<T>(sizeof(byte)).AsReadOnly();
            return new SnapshotChunkComponents<T>(
                snapshot.ChunkEntities.GetSubArray(type.ChunkEntityOffset, type.ChunkEntityCount).AsReadOnly(),
                values,
                snapshot.ChunkGroupMemberRanges.GetSubArray(type.ChunkGroupMemberRangeOffset, type.ChunkGroupCount).AsReadOnly());
        }
    }
}
