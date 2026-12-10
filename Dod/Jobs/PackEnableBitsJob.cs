using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using ECSave;
using ECSave.Codec;

namespace ECSave.Dod.Jobs
{
    /// <summary>Packs one type's row-oriented enable states into the canonical low-bit-first form.</summary>
    [BurstCompile]
    internal struct PackEnableBitsJob : IJobParallelFor
    {
        [ReadOnly] public NativeArray<byte> RowStates;
        [NativeDisableParallelForRestriction] public NativeArray<byte> PackedBits;
        public int RowOffset;
        public int RowCount;
        public int PackedByteOffset;
        public ErrorWriter Errors;

        public void Execute(int packedByteIndex)
        {
            if (RowOffset < 0 || RowCount < 0 || PackedByteOffset < 0 ||
                packedByteIndex < 0 || (long)packedByteIndex >= ((long)RowCount + 7) / 8)
            {
                Errors.Push(StoredErrorCode.SnapshotInconsistent, itemIndex: packedByteIndex);
                return;
            }

            long destinationIndexLong = (long)PackedByteOffset + packedByteIndex;
            long packedEnd = (long)PackedByteOffset + ((long)RowCount + 7) / 8;
            if (destinationIndexLong < PackedByteOffset || destinationIndexLong >= packedEnd ||
                packedEnd > PackedBits.Length)
            {
                Errors.Push(StoredErrorCode.SnapshotInconsistent, itemIndex: destinationIndexLong);
                return;
            }
            int destinationIndex = (int)destinationIndexLong;

            int firstRow = packedByteIndex * 8;
            int rowsInByte = RowCount - firstRow;
            if (rowsInByte > 8) rowsInByte = 8;
            long sourceStart = (long)RowOffset + firstRow;
            if (sourceStart + rowsInByte > RowStates.Length)
            {
                Errors.Push(StoredErrorCode.SnapshotInconsistent, itemIndex: sourceStart < RowStates.Length ? RowStates.Length : sourceStart);
                return;
            }

            byte packed = 0;
            for (int bit = 0; bit < rowsInByte; bit++)
            {
                if (RowStates[(int)sourceStart + bit] != 0)
                    packed |= (byte)(1 << bit);
            }

            PackedBits[destinationIndex] = packed;
        }
    }
}
