using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;

namespace ECSave.Dod.Jobs
{
    [BurstCompile]
    internal struct IndexLoadRegionJob : IJob
    {
        [ReadOnly] internal NativeArray<Entity>.ReadOnly Region;
        internal NativeParallelHashSet<Entity> Index;

        public void Execute()
        {
            foreach (var entity in Region) Index.Add(entity);
        }
    }

    [BurstCompile]
    internal struct IndexLoadRegionBatchJob : IJobParallelForBatch
    {
        [ReadOnly] internal NativeArray<Entity>.ReadOnly Region;
        internal NativeParallelHashSet<Entity>.ParallelWriter Index;

        public void Execute(int startIndex, int count)
        {
            int end = startIndex + count;
            for (int i = startIndex; i < end; i++) Index.Add(Region[i]);
        }
    }

    [BurstCompile]
    internal struct CollectRegionMatchesJob : IJob
    {
        [ReadOnly] internal NativeArray<Entity> Candidates;
        [ReadOnly] internal NativeParallelHashSet<Entity>.ReadOnly Region;
        internal NativeParallelHashSet<Entity> Matches;

        public void Execute()
        {
            foreach (var entity in Candidates)
                if (Region.Contains(entity)) Matches.Add(entity);
        }
    }
}
