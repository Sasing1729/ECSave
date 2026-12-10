using Unity.Burst;
using Unity.Burst.Intrinsics;
using Unity.Entities;
using Unity.Jobs;

namespace ECSave.EcsGateway.Unmanaged
{
    /// <summary>Adapts the ECS-specific chunk callback to an ECS-independent processor contract.</summary>
    [BurstCompile]
    internal struct ChunkJob<TProcessor> : IJobChunk
        where TProcessor : struct, IChunkProcessor
    {
        public TProcessor Processor;
        public EntityTypeHandle EntityType;

        internal static JobHandle ScheduleOrdered(EntityQuery query, EntityTypeHandle entityType, TProcessor processor,
            JobHandle dependency = default)
        {
            var job = new ChunkJob<TProcessor> { EntityType = entityType, Processor = processor };
            return JobChunkExtensions.Schedule(job, query, dependency);
        }

        internal static JobHandle ScheduleParallel(EntityQuery query, EntityTypeHandle entityType,
            TProcessor processor, JobHandle dependency)
        {
            var job = new ChunkJob<TProcessor> { EntityType = entityType, Processor = processor };
            return job.ScheduleParallel(query, dependency);
        }

        public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex,
            bool useEnabledMask, in v128 chunkEnabledMask)
        {
            var view = new ChunkView(chunk, EntityType, useEnabledMask, chunkEnabledMask);
            Processor.Process(in view, unfilteredChunkIndex);
        }
    }
}
