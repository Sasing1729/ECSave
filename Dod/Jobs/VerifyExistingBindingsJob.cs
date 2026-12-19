using ECSave.Dod.Store;
using ECSave.EcsGateway.Unmanaged;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using Unity.Jobs;

[assembly: RegisterGenericJobType(typeof(ChunkJob<ECSave.Dod.Jobs.VerifyExistingBindingsJob>))]

namespace ECSave.Dod.Jobs
{
    internal struct VerifyExistingBindingsJob : IChunkProcessor
    {
        [ReadOnly] internal ComponentTypeHandle<ECSaveTracked> Markers;
        [ReadOnly] internal MappingSlotLookup Slots;
        [ReadOnly] internal UnsafeHashMap<Entity, int>.ReadOnly Targets;
        [ReadOnly] internal NativeArray<PlanEntry> Entries;
        [ReadOnly] internal NativeArray<PiStateRecord> Expected;
        [NativeDisableParallelForRestriction] internal NativeArray<byte> Verified;
        internal byte Pass;

        public void Process(in ChunkView chunk, int chunkIndex)
        {
            var entities = chunk.Entities;
            var markers = chunk.GetTrackingMarkers(ref Markers);
            var rows = chunk.Rows();
            while (rows.MoveNext())
            {
                int row = rows.Current;
                var entity = entities[row];
                if (!Targets.TryGetValue(entity, out int index)) continue;
                var entry = Entries[index];
                var expected = Expected[index];
                var marker = markers[row];
                if (entry.Action == PlanAction.Update && entry.EntityIndex == index && entry.Target == entity &&
                    marker.Slot == expected.Slot && marker.Generation == expected.Generation &&
                    Slots.TryRead(entity, marker.Slot, marker.Generation, out var current) &&
                    current.Id == expected.Id && current.Flags == expected.Flags && Slots.IsIndexed(in current))
                    Verified[index] = Pass;
            }
        }
    }
}
