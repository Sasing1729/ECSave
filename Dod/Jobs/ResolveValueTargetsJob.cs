using ECSave.EcsGateway.Unmanaged;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using Unity.Jobs;

[assembly: RegisterGenericJobType(typeof(ChunkJob<ECSave.Dod.Jobs.ResolveValueTargetsJob>))]

namespace ECSave.Dod.Jobs
{
    internal struct ResolveValueTargetsJob : IChunkProcessor
    {
        [ReadOnly] internal UnsafeHashMap<Entity, int>.ReadOnly Targets;
        [NativeDisableParallelForRestriction] internal NativeArray<Entity> Resolved;

        public void Process(in ChunkView chunk, int chunkIndex)
        {
            var entities = chunk.Entities;
            var rows = chunk.Rows();
            while (rows.MoveNext())
            {
                var entity = entities[rows.Current];
                if (Targets.TryGetValue(entity, out int index)) Resolved[index] = entity;
            }
        }
    }
}
