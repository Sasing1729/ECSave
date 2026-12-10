using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using ECSave;
using ECSave.EcsGateway.Unmanaged;
using ECSave.Codec;
using Unity.Jobs;

[assembly: RegisterGenericJobType(typeof(ChunkJob<ECSave.Dod.Jobs.CountChunkJob>))]

namespace ECSave.Dod.Jobs
{
    internal unsafe struct CountChunkJob : IChunkProcessor
    {
        [NativeDisableParallelForRestriction]
        public NativeArray<int> Counts;

        [NativeDisableParallelForRestriction]
        public NativeArray<int> BufferElementCounts;

        public bool IsBuffer;
        public bool CheckTargetPresence;
        public TypeAccess Access;
        public ErrorWriter Errors;

        public void Process(in ChunkView chunk, int chunkIndex)
        {
            if ((uint)chunkIndex >= (uint)Counts.Length ||
                (IsBuffer && (uint)chunkIndex >= (uint)BufferElementCounts.Length))
            {
                Errors.Push(StoredErrorCode.SnapshotInconsistent, itemIndex: chunkIndex);
                return;
            }

            if (CheckTargetPresence && !chunk.Has(ref Access))
            {
                Counts[chunkIndex] = 0;
                if (IsBuffer) BufferElementCounts[chunkIndex] = 0;
                return;
            }

            if (!IsBuffer)
            {
                Counts[chunkIndex] = chunk.MatchedCount;
                return;
            }

            var rows = chunk.Rows();
            var count = 0;
            long elementCount = 0;
            while (rows.MoveNext())
            {
                count++;
                chunk.GetBufferDataPtrRO(ref Access, rows.Current, out var length);
                if (length < 0)
                    Errors.Push(StoredErrorCode.SnapshotInconsistent, itemIndex: chunkIndex);
                else
                    elementCount += length;
            }

            Counts[chunkIndex] = count;
            if (elementCount > int.MaxValue)
            {
                Errors.Push(StoredErrorCode.LimitExceeded, itemIndex: chunkIndex, detail: elementCount);
                BufferElementCounts[chunkIndex] = int.MaxValue;
            }
            else
            {
                BufferElementCounts[chunkIndex] = (int)elementCount;
            }
        }
    }
}
