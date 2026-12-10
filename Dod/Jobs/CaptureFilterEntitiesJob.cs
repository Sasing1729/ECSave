using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using ECSave;
using ECSave.Dod.Store;
using ECSave.EcsGateway.Unmanaged;
using ECSave.Codec;
using Unity.Jobs;

[assembly: RegisterGenericJobType(typeof(ChunkJob<ECSave.Dod.Jobs.CaptureFilterEntitiesJob>))]

namespace ECSave.Dod.Jobs
{
    /// <summary>Records query matches during S2 without requiring the registered target type.</summary>
    internal struct CaptureFilterEntitiesJob : IChunkProcessor
    {
        [ReadOnly] public NativeArray<int> PlannedChunkCounts;
        [ReadOnly] public NativeArray<int> ChunkOffsets;
        [NativeDisableParallelForRestriction] public NativeArray<int> CapturedChunkCounts;
        [NativeDisableParallelForRestriction] public NativeArray<Entity> EntityOutput;
        public int OutputOffset;
        public int OutputCount;
        public int TypeIndex;
        public ErrorWriter Errors;

        public void Process(in ChunkView chunk, int chunkIndex)
        {
            if ((uint)chunkIndex >= (uint)PlannedChunkCounts.Length ||
                (uint)chunkIndex >= (uint)ChunkOffsets.Length ||
                (uint)chunkIndex >= (uint)CapturedChunkCounts.Length)
            {
                Errors.Push(StoredErrorCode.SnapshotInconsistent, TypeIndex, itemIndex: chunkIndex);
                return;
            }

            int expected = PlannedChunkCounts[chunkIndex];
            int start = ChunkOffsets[chunkIndex];
            if (expected < 0 || start < 0 || (long)start + expected > OutputCount ||
                OutputOffset < 0 || (long)OutputOffset + OutputCount > EntityOutput.Length)
            {
                Errors.Push(StoredErrorCode.SnapshotInconsistent, TypeIndex, itemIndex: chunkIndex,
                    detail: expected);
                return;
            }

            int captured = 0;
            RowEnumerator rows = chunk.Rows();
            while (rows.MoveNext())
            {
                if (captured >= expected)
                {
                    Errors.Push(StoredErrorCode.SnapshotInconsistent, TypeIndex, itemIndex: chunkIndex,
                        detail: captured + 1);
                    captured++;
                    continue;
                }

                EntityOutput[OutputOffset + start + captured] = chunk.Entities[rows.Current];
                captured++;
            }

            CapturedChunkCounts[chunkIndex] = captured;
            if (captured != expected)
                Errors.Push(StoredErrorCode.SnapshotInconsistent, TypeIndex, itemIndex: chunkIndex,
                    detail: captured - expected);
        }
    }
}
