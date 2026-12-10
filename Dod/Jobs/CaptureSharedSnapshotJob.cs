using ECSave.Codec;
using ECSave.EcsGateway.Unmanaged;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using Unity.Jobs;

[assembly: RegisterGenericJobType(typeof(ChunkJob<ECSave.Dod.Jobs.CaptureSharedSnapshotJob>))]

namespace ECSave.Dod.Jobs
{
    internal struct CaptureSharedSnapshotJob : IChunkProcessor
    {
        [ReadOnly] internal NativeArray<int> RowCounts;
        [ReadOnly] internal NativeArray<int> RowOffsets;
        [NativeDisableParallelForRestriction] internal NativeArray<int> CapturedCounts;
        [NativeDisableParallelForRestriction] internal NativeArray<Entity> Entities;
        [NativeDisableParallelForRestriction] internal NativeArray<int> RowSharedIndices;
        internal TypeAccess Access;
        internal ErrorWriter Errors;

        public void Process(in ChunkView chunk, int chunkIndex)
        {
            if ((uint)chunkIndex >= (uint)RowCounts.Length)
            {
                Errors.Push(StoredErrorCode.SnapshotInconsistent, Access.TypeIndex, itemIndex: chunkIndex);
                return;
            }
            int start = RowOffsets[chunkIndex];
            int count = RowCounts[chunkIndex];
            if (count < 0 || start < 0 || start > Entities.Length - count || start > RowSharedIndices.Length - count)
            {
                Errors.Push(StoredErrorCode.SnapshotInconsistent, Access.TypeIndex, itemIndex: chunkIndex);
                return;
            }
            var rows = chunk.Rows();
            var entities = chunk.Entities;
            int index = chunk.GetSharedComponentIndex(ref Access);
            int written = 0;
            while (rows.MoveNext())
            {
                if (index == -1 || written == count)
                {
                    Errors.Push(StoredErrorCode.SnapshotInconsistent, Access.TypeIndex, itemIndex: chunkIndex);
                    return;
                }
                Entities[start + written] = entities[rows.Current];
                RowSharedIndices[start + written++] = index;
            }
            CapturedCounts[chunkIndex] = written;
            if (written != count) Errors.Push(StoredErrorCode.SnapshotInconsistent, Access.TypeIndex, itemIndex: chunkIndex);
        }
    }
}
