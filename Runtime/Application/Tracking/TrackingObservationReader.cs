using ECSave.Dod.Jobs;
using ECSave.Dod.Store;
using ECSave.EcsGateway.Managed;
using ECSave.EcsGateway.Unmanaged;
using Unity.Collections;
using Unity.Entities;

namespace ECSave.Application.Tracking
{
    internal static class TrackingObservationReader
    {
        internal static NativeList<TrackingObservation> ReadTargets(EntityManager manager, EntityQuery query, bool readMarkers)
        {
            int count = EcsQueries.CountMatchingEntities(query);
            var observations = new NativeList<TrackingObservation>(count, Allocator.TempJob);
            if (count == 0) return observations;
            try
            {
                var processor = new TrackingDeltaJob
                {
                    Observations = observations,
                    ReadMarkers = readMarkers,
                    MarkerHandle = EcsTypes.GetTrackingMarkerHandle(manager),
                };
                ChunkJob<TrackingDeltaJob>.ScheduleOrdered(query, EcsTypes.GetEntityTypeHandle(manager), processor).Complete();
                return observations;
            }
            catch
            {
                observations.Dispose();
                throw;
            }
        }
    }
}
