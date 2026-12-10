using ECSave.Dod.Store;
using ECSave.EcsGateway.Unmanaged;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using Unity.Jobs;

[assembly: RegisterGenericJobType(typeof(ChunkJob<ECSave.Dod.Jobs.ObserveTrackingSlotsJob>))]

namespace ECSave.Dod.Jobs
{
    internal enum PiSlotObservation : byte { Missing, Destroyed, Alive }

    internal struct ObserveTrackingSlotsJob : IChunkProcessor
    {
        [ReadOnly] internal ComponentTypeHandle<ECSaveTracked> MarkerHandle;
        [ReadOnly] internal ComponentTypeHandle<ECSaveAlive> AliveHandle;
        [ReadOnly] internal TrackingSlotLookup Slots;
        [NativeDisableParallelForRestriction] internal NativeArray<PiSlotObservation> Observations;

        public void Process(in ChunkView chunk, int chunkIndex)
        {
            var entities = chunk.Entities;
            var markers = chunk.GetTrackingMarkers(ref MarkerHandle);
            var observation = chunk.HasAliveTrackingMarker(ref AliveHandle) ? PiSlotObservation.Alive : PiSlotObservation.Destroyed;
            for (int row = 0; row < chunk.Count; row++)
            {
                var marker = markers[row];
                // The stored Entity and generation give each slot at most one writer.
                if (Slots.Matches(marker.Slot, marker.Generation, entities[row]))
                    Observations[marker.Slot] = observation;
            }
        }
    }
}
