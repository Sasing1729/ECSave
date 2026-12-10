using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace ECSave.Dod.Store
{
    internal struct ScheduledValueSnapshot
    {
        public NativeArray<TypeSnapshot> Types;
        public NativeList<Entity> Entities;
        public NativeList<byte> Values;
        public NativeList<bool> EnableStates;
        public NativeList<int2> BufferRanges;
        public NativeList<int> SharedValueIds;
        public NativeList<int2> ChunkGroupMemberRanges;
        public NativeList<Entity> ChunkEntities;

        internal SnapshotData AsSnapshotData() => new SnapshotData
        {
            Types = Types, TypeCount = Types.Length, Entities = Entities.AsArray(),
            Values = Values.AsArray(), BufferRanges = BufferRanges.AsArray(),
            SharedValueIds = SharedValueIds.AsArray(),
            ChunkGroupMemberRanges = ChunkGroupMemberRanges.AsArray(), ChunkEntities = ChunkEntities.AsArray(),
        };
    }
}
