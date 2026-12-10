using ECSave.Dod.Store;
using Unity.Collections;
using Unity.Entities;

namespace ECSave
{
    public readonly struct SnapshotSharedIndices
    {
        public NativeArray<Entity>.ReadOnly Entities { get; }
        public NativeArray<int>.ReadOnly ValueIds { get; }
        public int ValueCount { get; }

        private SnapshotSharedIndices(NativeArray<Entity> entities, NativeArray<int> valueIds, int valueCount)
        {
            Entities = entities.AsReadOnly();
            ValueIds = valueIds.AsReadOnly();
            ValueCount = valueCount;
        }

        internal static SnapshotSharedIndices FromSnapshot(in SnapshotData snapshot, in TypeSnapshot type)
        {
            if (type.Kind != TypeKind.SharedComponent || type.EntityCount == 0) return default;
            return new SnapshotSharedIndices(
                snapshot.Entities.GetSubArray(type.EntityOffset, type.EntityCount),
                snapshot.SharedValueIds.GetSubArray(type.SharedValueIdOffset, type.EntityCount),
                type.SharedValueCount);
        }
    }
}
