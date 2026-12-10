using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using Unity.Mathematics;
using ECSave;
using ECSave.Dod.Store;
using ECSave.EcsGateway.Unmanaged;
using ECSave.Codec;
using Unity.Jobs;

[assembly: RegisterGenericJobType(typeof(ChunkJob<ECSave.Dod.Jobs.CaptureSectionJob>))]

namespace ECSave.Dod.Jobs
{
    /// <summary>Captures Component or Buffer rows into pre-sized flat snapshot buffers.</summary>
    internal unsafe struct CaptureSectionJob : IChunkProcessor
    {
        [ReadOnly] public NativeArray<int> PlannedChunkCounts;
        [ReadOnly] public NativeArray<int> ChunkOffsets;
        [ReadOnly] public NativeArray<int> PlannedChunkElementCounts;
        [ReadOnly] public NativeArray<int> ChunkElementOffsets;

        [NativeDisableParallelForRestriction] public NativeArray<int> CapturedChunkCounts;
        [NativeDisableParallelForRestriction] public NativeArray<int> CapturedChunkElementCounts;
        [NativeDisableParallelForRestriction] public NativeArray<Entity> EntityOutput;
        [NativeDisableParallelForRestriction] public NativeArray<byte> ValueOutput;
        [NativeDisableParallelForRestriction] public NativeArray<int2> BufferRangeOutput;
        [NativeDisableParallelForRestriction] public NativeArray<byte> EnableStateOutput;

        public TypeAccess Access;
        public TypeKind Kind;
        public int TypeIndex;
        public int RuntimeSize;
        public int EntityOffset;
        public int EntityCount;
        public int ValueByteOffset;
        public int ValueByteLength;
        public int BufferRangeOffset;
        public int BufferElementByteOffset;
        public int BufferElementByteLength;
        public int EnableStateOffset;
        public bool IsEnableable;
        public bool CheckTargetPresence;
        public ErrorWriter Errors;

        public void Process(in ChunkView chunk, int chunkIndex)
        {
            if (Kind != TypeKind.Component && Kind != TypeKind.Buffer)
            {
                Errors.Push(StoredErrorCode.SnapshotInconsistent, TypeIndex, itemIndex: chunkIndex);
                return;
            }

            if (!HasChunkSlots(chunkIndex))
            {
                Errors.Push(StoredErrorCode.SnapshotInconsistent, TypeIndex, itemIndex: chunkIndex);
                return;
            }

            int expectedRows = PlannedChunkCounts[chunkIndex];
            int rowOffset = ChunkOffsets[chunkIndex];
            int expectedElements = Kind == TypeKind.Buffer ? PlannedChunkElementCounts[chunkIndex] : 0;
            int elementOffset = Kind == TypeKind.Buffer ? ChunkElementOffsets[chunkIndex] : 0;
            if (expectedRows < 0 || rowOffset < 0 || expectedElements < 0 || elementOffset < 0)
            {
                Errors.Push(StoredErrorCode.SnapshotInconsistent, TypeIndex, itemIndex: chunkIndex);
                return;
            }
            if (CheckTargetPresence && !chunk.Has(ref Access))
            {
                CapturedChunkCounts[chunkIndex] = 0;
                if (Kind == TypeKind.Buffer) CapturedChunkElementCounts[chunkIndex] = 0;
                if (expectedRows != 0 || expectedElements != 0)
                    Errors.Push(StoredErrorCode.SnapshotInconsistent, TypeIndex, itemIndex: chunkIndex);
                return;
            }
            if (Kind == TypeKind.Component && !chunk.UseEnabledMask && expectedRows == chunk.Count &&
                TryCaptureWholeComponentChunk(in chunk, rowOffset, expectedRows))
            {
                CapturedChunkCounts[chunkIndex] = expectedRows;
                return;
            }
            if (Kind == TypeKind.Buffer &&
                (BufferElementByteOffset < 0 || BufferElementByteLength < 0 ||
                 (long)BufferElementByteOffset + BufferElementByteLength > ValueOutput.Length ||
                 BufferRangeOffset < 0 || (long)BufferRangeOffset + EntityCount > BufferRangeOutput.Length))
            {
                Errors.Push(StoredErrorCode.SnapshotInconsistent, TypeIndex, itemIndex: chunkIndex);
                return;
            }
            int capturedRows = 0;
            long capturedElements = 0;
            bool rowOverflowReported = false;
            bool elementOverflowReported = false;

            RowEnumerator rows = chunk.Rows();
            while (rows.MoveNext())
            {
                int row = rows.Current;
                long typeRow = (long)rowOffset + capturedRows;
                if (capturedRows >= expectedRows || typeRow < 0 || typeRow >= EntityCount)
                {
                    if (!rowOverflowReported)
                    {
                        Errors.Push(StoredErrorCode.SnapshotInconsistent, TypeIndex, itemIndex: chunkIndex,
                            detail: expectedRows);
                        rowOverflowReported = true;
                    }
                    capturedRows++;
                    if (Kind == TypeKind.Buffer)
                    {
                        chunk.GetBufferDataPtrRO(ref Access, row, out int skippedLength);
                        if (skippedLength < 0)
                            Errors.Push(StoredErrorCode.SnapshotInconsistent, TypeIndex, itemIndex: chunkIndex);
                        else
                            capturedElements += skippedLength;
                    }
                    continue;
                }

                long entityIndexLong = (long)EntityOffset + typeRow;
                long entityEnd = (long)EntityOffset + EntityCount;
                if (!IsIndexInRange(entityIndexLong, EntityOutput.Length) ||
                    EntityOffset < 0 || entityEnd > EntityOutput.Length)
                {
                    Errors.Push(StoredErrorCode.SnapshotInconsistent, TypeIndex, itemIndex: entityIndexLong);
                    capturedRows++;
                    continue;
                }
                int entityIndex = (int)entityIndexLong;

                EntityOutput[entityIndex] = chunk.Entities[row];

                if (Kind == TypeKind.Component)
                    CaptureComponentRow(in chunk, row, typeRow, entityIndex);
                else if (Kind == TypeKind.Buffer)
                    CaptureBufferRow(in chunk, row, typeRow, entityIndex, elementOffset,
                        expectedElements, ref capturedElements, ref elementOverflowReported, chunkIndex);

                if (IsEnableable)
                {
                    long stateIndex = (long)EnableStateOffset + typeRow;
                    long stateEnd = (long)EnableStateOffset + EntityCount;
                    if (stateIndex >= 0 && stateIndex < EnableStateOutput.Length &&
                        EnableStateOffset >= 0 && stateEnd <= EnableStateOutput.Length)
                        EnableStateOutput[(int)stateIndex] = chunk.IsEnabled(ref Access, row) ? (byte)1 : (byte)0;
                    else
                        Errors.Push(StoredErrorCode.SnapshotInconsistent, TypeIndex, itemIndex: stateIndex);
                }

                capturedRows++;
            }

            CapturedChunkCounts[chunkIndex] = capturedRows;
            if (Kind == TypeKind.Buffer)
            {
                CapturedChunkElementCounts[chunkIndex] = capturedElements > int.MaxValue
                    ? int.MaxValue
                    : (int)capturedElements;
                if (capturedElements != expectedElements && !elementOverflowReported)
                    Errors.Push(StoredErrorCode.SnapshotInconsistent, TypeIndex, itemIndex: chunkIndex,
                        detail: capturedElements - expectedElements);
            }

            if (capturedRows != expectedRows && !rowOverflowReported)
                Errors.Push(StoredErrorCode.SnapshotInconsistent, TypeIndex, itemIndex: chunkIndex,
                    detail: capturedRows - expectedRows);
        }

        private bool TryCaptureWholeComponentChunk(in ChunkView chunk, int rowOffset, int rowCount)
        {
            if ((long)rowOffset + rowCount > EntityCount ||
                !IsSliceInRange(EntityOffset, EntityCount, EntityOutput.Length) ||
                (IsEnableable && !IsSliceInRange(EnableStateOffset, EntityCount, EnableStateOutput.Length)))
                return false;

            long valueOffset = (long)rowOffset * RuntimeSize;
            long byteCount = (long)rowCount * RuntimeSize;
            void* values = null;
            if (RuntimeSize != 0)
            {
                if (!IsSliceInRange(ValueByteOffset, ValueByteLength, ValueOutput.Length) ||
                    !IsSliceInRange(valueOffset, byteCount, ValueByteLength))
                    return false;

                values = chunk.GetComponentDataPtrRO(ref Access);
                if (values == null) return false;
            }

            UnsafeUtility.MemCpy((Entity*)EntityOutput.GetUnsafePtr() + EntityOffset + rowOffset,
                chunk.Entities.GetUnsafeReadOnlyPtr(), (long)rowCount * sizeof(Entity));
            if (byteCount > 0)
                UnsafeUtility.MemCpy((byte*)ValueOutput.GetUnsafePtr() + ValueByteOffset + valueOffset, values, byteCount);

            if (IsEnableable)
            {
                var enabled = chunk.GetEnabledStates(ref Access);
                byte* states = (byte*)EnableStateOutput.GetUnsafePtr() + EnableStateOffset + rowOffset;
                for (int row = 0; row < rowCount; row++)
                    states[row] = enabled[row] ? (byte)1 : (byte)0;
            }

            return true;
        }

        private void CaptureComponentRow(in ChunkView chunk, int row, long typeRow, int entityIndex)
        {
            if (RuntimeSize == 0) return;
            long destination = (long)ValueByteOffset + typeRow * RuntimeSize;
            if (destination < 0 || destination + RuntimeSize > ValueOutput.Length)
            {
                Errors.Push(StoredErrorCode.SnapshotInconsistent, TypeIndex, itemIndex: entityIndex);
                return;
            }
            long typeValueEnd = (long)ValueByteOffset + ValueByteLength;
            if (ValueByteOffset < 0 || ValueByteLength < 0 || destination + RuntimeSize > typeValueEnd)
            {
                Errors.Push(StoredErrorCode.SnapshotInconsistent, TypeIndex, itemIndex: entityIndex);
                return;
            }

            byte* componentBase = (byte*)chunk.GetComponentDataPtrRO(ref Access);
            if (componentBase == null)
            {
                Errors.Push(StoredErrorCode.SnapshotInconsistent, TypeIndex, itemIndex: entityIndex);
                return;
            }
            byte* source = componentBase + row * RuntimeSize;
            CopyBytes(ValueOutput, (int)destination, source, RuntimeSize);
        }

        private void CaptureBufferRow(in ChunkView chunk, int row, long typeRow, int entityOffset,
            int elementOffset, int expectedElements, ref long capturedElements,
            ref bool overflowReported, int chunkIndex)
        {
            byte* source = (byte*)chunk.GetBufferDataPtrRO(ref Access, row, out int length);
            long localStart = capturedElements;
            long nextTotal = capturedElements + length;
            long rowRangeIndex = (long)BufferRangeOffset + typeRow;

            long destination = (long)BufferElementByteOffset +
                ((long)elementOffset + localStart) * RuntimeSize;
            long byteLength = (long)length * RuntimeSize;
            bool withinChunk = localStart >= 0 && length >= 0 && nextTotal <= expectedElements;
            bool withinValues = destination >= 0 && byteLength >= 0 &&
                destination + byteLength <= ValueOutput.Length &&
                (long)elementOffset + nextTotal >= 0 &&
                ((long)elementOffset + nextTotal) * RuntimeSize <= BufferElementByteLength;
            long rangeEnd = (long)BufferRangeOffset + EntityCount;
            bool withinRanges = rowRangeIndex >= 0 && rowRangeIndex < BufferRangeOutput.Length &&
                                rowRangeIndex < rangeEnd && typeRow >= 0 && typeRow < EntityCount &&
                                BufferRangeOffset >= 0 && rangeEnd <= BufferRangeOutput.Length;

            long rangeStart = (long)elementOffset + localStart;
            if (withinRanges && rangeStart <= int.MaxValue && rangeStart >= 0 && length >= 0)
                BufferRangeOutput[(int)rowRangeIndex] = new int2((int)rangeStart, length);
            else
                Errors.Push(StoredErrorCode.SnapshotInconsistent, TypeIndex, itemIndex: entityOffset + typeRow);

            if (withinChunk && withinValues)
            {
                CopyBytes(ValueOutput, (int)destination, source, (int)byteLength);
            }
            else if (!overflowReported)
            {
                Errors.Push(StoredErrorCode.SnapshotInconsistent, TypeIndex, itemIndex: chunkIndex,
                    detail: nextTotal - expectedElements);
                overflowReported = true;
            }

            capturedElements = nextTotal;
        }

        private bool HasChunkSlots(int chunkIndex)
        {
            if (!IsIndexInRange(chunkIndex, PlannedChunkCounts.Length) ||
                !IsIndexInRange(chunkIndex, ChunkOffsets.Length) ||
                !IsIndexInRange(chunkIndex, CapturedChunkCounts.Length))
                return false;

            if (Kind != TypeKind.Buffer) return true;
            return IsIndexInRange(chunkIndex, PlannedChunkElementCounts.Length) &&
                   IsIndexInRange(chunkIndex, ChunkElementOffsets.Length) &&
                   IsIndexInRange(chunkIndex, CapturedChunkElementCounts.Length);
        }

        private static bool IsIndexInRange(long index, int length) => index >= 0 && index < length;

        private static bool IsSliceInRange(long offset, long length, int capacity) =>
            offset >= 0 && length >= 0 && offset + length <= capacity;

        private static void CopyBytes(NativeArray<byte> destination, int destinationOffset,
            byte* source, int length)
        {
            for (int i = 0; i < length; i++)
                destination[destinationOffset + i] = source[i];
        }
    }
}
