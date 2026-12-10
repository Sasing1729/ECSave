using ECSave.EcsGateway.Unmanaged;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;

[assembly: RegisterGenericJobType(typeof(ChunkJob<ECSave.Dod.Jobs.TrackingDeltaJob>))]

namespace ECSave.Dod.Jobs
{
    internal struct TrackingObservation
    {
        internal Entity Entity;
        internal ECSaveTracked Marker;
    }

    internal struct TrackingDeltaJob : IChunkProcessor
    {
        internal NativeList<TrackingObservation> Observations;
        [ReadOnly] internal ComponentTypeHandle<ECSaveTracked> MarkerHandle;
        internal bool ReadMarkers;

        public void Process(in ChunkView chunk, int chunkIndex)
        {
            var entities = chunk.Entities;
            var markers = ReadMarkers ? chunk.GetTrackingMarkers(ref MarkerHandle) : default;
            var rows = chunk.Rows();
            while (rows.MoveNext())
            {
                int row = rows.Current;
                Observations.AddNoResize(new TrackingObservation { Entity = entities[row], Marker = ReadMarkers ? markers[row] : default });
            }
        }
    }
}
