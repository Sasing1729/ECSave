using ECSave.Dod.Store;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace ECSave
{
    public readonly struct SnapshotBuffers<T> where T : unmanaged
    {
        public NativeArray<Entity>.ReadOnly Entities { get; }
        public NativeArray<T>.ReadOnly Elements { get; }
        public NativeArray<int2>.ReadOnly Ranges { get; }

        private SnapshotBuffers(NativeArray<Entity> entities, NativeArray<T> elements, NativeArray<int2> ranges)
        {
            Entities = entities.AsReadOnly();
            Elements = elements.AsReadOnly();
            Ranges = ranges.AsReadOnly();
        }

        internal static SnapshotBuffers<T> FromSnapshot(in SnapshotData snapshot, in TypeSnapshot type)
        {
            if (type.Kind != TypeKind.Buffer || type.EntityCount == 0) return default;
            var elements = type.BufferElementByteLength == 0 ? default :
                snapshot.Values.GetSubArray(type.BufferElementByteOffset, type.BufferElementByteLength).Reinterpret<T>(sizeof(byte));
            return new SnapshotBuffers<T>(
                snapshot.Entities.GetSubArray(type.EntityOffset, type.EntityCount),
                elements,
                snapshot.BufferRanges.GetSubArray(type.BufferRangeOffset, type.EntityCount));
        }
    }
}
