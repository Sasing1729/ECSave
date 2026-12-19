using ECSave.Codec.Format;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;

namespace ECSave.Dod.Validation
{
    internal enum ValidationBatchKind : byte { RowIndices, References, FilterBits }

    internal struct SectionValidationBatch
    {
        public int SectionIndex;
        public ValidationBatchKind Kind;
        public uint Start;
        public uint Count;
    }

    [BurstCompile]
    internal struct ValidateSaveDataJob : IJob
    {
        [ReadOnly] public NativeArray<byte> Bytes;
        [ReadOnly] public NativeArray<SectionEntry> Sections;
        public HeaderInfo Header;
        public ValidationBounds Bounds;
        public ValidationScratch Scratch;
        public NativeArray<StoredErrorCode> Error;
        public NativeArray<SavedEntityRecord> Rows;

        public void Execute()
        {
            SaveDataValidator.ValidateAfterChecksum(Bytes, in Header, Sections, in Bounds, Scratch, out _, out var error, Rows);
            Error[0] = error;
        }

        internal bool TryGetCompletedView(out SaveDataView view, out StoredErrorCode error)
        {
            error = Error[0];
            view = error == default ? new SaveDataView(Bytes, in Header, Sections, Rows) : default;
            return error == default;
        }
    }

    [BurstCompile]
    internal struct ValidateEntityTableJob : IJob
    {
        [ReadOnly] public NativeArray<byte> Bytes;
        [ReadOnly] public NativeArray<SectionEntry> Sections;
        public ValidationBounds Bounds;
        public ValidationScratch Scratch;
        public NativeArray<StoredErrorCode> Error;
        public NativeArray<uint> DerivedCount;
        public NativeArray<SavedEntityRecord> Rows;

        public void Execute()
        {
            EntityTableValidator.ValidateEntityTable(Bytes, Sections, in Bounds, Scratch, out uint derivedCount, out var error, Rows);
            DerivedCount[0] = derivedCount;
            Error[0] = error;
        }
    }

    [BurstCompile]
    internal struct ValidateSectionMetadataJob : IJob
    {
        [ReadOnly] public NativeArray<byte> Bytes;
        [ReadOnly] public NativeArray<SectionEntry> Sections;
        [ReadOnly] public NativeArray<uint> DerivedCount;
        [ReadOnly] public NativeArray<StoredErrorCode> EntityError;
        public ValidationBounds Bounds;
        [ReadOnly] public NativeArray<byte> EntityBits;
        public NativeArray<byte> MembershipBits;
        public NativeArray<StoredErrorCode> MetaErrors;

        public void Execute()
        {
            if (EntityError[0] != default) return;
            var scratch = new ValidationScratch { EntityBits = EntityBits, MembershipBits = MembershipBits };
            SaveDataValidator.ValidateSectionMetadata(Bytes, Sections, DerivedCount[0], in Bounds, scratch, MetaErrors);
        }
    }

    [BurstCompile]
    internal unsafe struct ValidateSectionRowsJob : IJobParallelFor
    {
        internal const int RowsPerBatch = 4096;
        [ReadOnly] public NativeArray<byte> Bytes;
        [ReadOnly] public NativeArray<SectionEntry> Sections;
        [ReadOnly] public NativeArray<SectionValidationBatch> Batches;
        [ReadOnly] public NativeArray<byte> EntityBits;
        [ReadOnly] public NativeArray<StoredErrorCode> EntityError;
        public int EntityCount;
        [NativeDisableParallelForRestriction] public NativeArray<StoredErrorCode> BatchErrors;
        [NativeDisableParallelForRestriction] public NativeArray<byte> BatchAnySet;

        public void Execute(int batchIndex)
        {
            if (EntityError[0] != default) return;
            var batch = Batches[batchIndex];
            var section = Sections[batch.SectionIndex];
            byte* data = (byte*)NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(Bytes);
            StoredErrorCode error;
            switch (batch.Kind)
            {
                case ValidationBatchKind.RowIndices:
                    TypeSectionValidator.ValidateRowIndicesRange(data, section.EntityIndicesOffset, batch.Start, batch.Count,
                        EntityCount, EntityBits, out error);
                    break;
                case ValidationBatchKind.References:
                    TypeSectionValidator.ValidateReferencesRange(data, section.ValuesOffset, batch.Start, batch.Count,
                        section.ElementSize, data + section.RefOffsetsOffset, section.RefFieldCount, EntityCount, out error);
                    break;
                default:
                    TypeSectionValidator.ValidateFilterBitsRange(data, section, batch.Start, batch.Count,
                        EntityCount, EntityBits, out bool anySet, out error);
                    BatchAnySet[batchIndex] = anySet ? (byte)1 : (byte)0;
                    break;
            }
            BatchErrors[batchIndex] = error;
        }
    }

    [BurstCompile]
    internal struct FinalizeSectionValidationJob : IJob
    {
        [ReadOnly] public NativeArray<SectionEntry> Sections;
        [ReadOnly] public NativeArray<SectionValidationBatch> Batches;
        [ReadOnly] public NativeArray<StoredErrorCode> MetaErrors;
        [ReadOnly] public NativeArray<StoredErrorCode> BatchErrors;
        [ReadOnly] public NativeArray<byte> BatchAnySet;
        [ReadOnly] public NativeArray<StoredErrorCode> EntityError;
        public NativeArray<StoredErrorCode> Error;

        public void Execute()
        {
            Error[0] = EntityError[0];
            if (Error[0] != default) return;
            if (MetaErrors[0] != default)
            {
                Error[0] = MetaErrors[0];
                return;
            }

            int batchCursor = 0;
            for (int sectionIndex = 0; sectionIndex < Sections.Length; sectionIndex++)
            {
                var section = Sections[sectionIndex];
                while (batchCursor < Batches.Length && Batches[batchCursor].SectionIndex == sectionIndex &&
                    Batches[batchCursor].Kind == ValidationBatchKind.RowIndices)
                {
                    if (BatchErrors[batchCursor] != default)
                    {
                        Error[0] = BatchErrors[batchCursor];
                        return;
                    }
                    batchCursor++;
                }

                if (MetaErrors[1 + sectionIndex] != default)
                {
                    Error[0] = MetaErrors[1 + sectionIndex];
                    return;
                }

                bool filterAnySet = false;
                while (batchCursor < Batches.Length && Batches[batchCursor].SectionIndex == sectionIndex)
                {
                    if (BatchErrors[batchCursor] != default)
                    {
                        Error[0] = BatchErrors[batchCursor];
                        return;
                    }
                    filterAnySet |= BatchAnySet[batchCursor] != 0;
                    batchCursor++;
                }

                if (section.Kind == (ushort)SectionKind.FilterMatch && !filterAnySet)
                {
                    Error[0] = StoredErrorCode.SectionMalformed;
                    return;
                }
            }
        }
    }
}
