using System;
using ECSave.Application.Execution;
using ECSave.Application.Pipeline;
using ECSave.Codec.Format;
using ECSave.Dod.Validation;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;

namespace ECSave.Application.Load
{
    /// <summary>The uncompressed bytes owned by this Load operation.</summary>
    internal readonly struct RawSaveBytes
    {
        internal readonly NativeArray<byte> Bytes;

        internal RawSaveBytes(NativeArray<byte> bytes) => Bytes = bytes;
    }

    internal readonly struct PendingEntityTable
    {
        internal readonly NativeArray<SavedEntityRecord>.ReadOnly Rows;
        internal readonly NativeArray<StoredErrorCode> Error;

        internal PendingEntityTable(in ValidateSaveDataJob validation)
        {
            Rows = validation.Rows.AsReadOnly();
            Error = validation.Error;
        }
    }

    [BurstCompile]
    internal sealed class ParseSaveDataStage : IStage<RawSaveBytes, SaveDataView>
    {
        internal static SaveDataView ParseImmediately(in RawSaveBytes input, BufferScope buffers)
        {
            using var scratch = new ValidationBuffers();
            var validation = Prepare(input.Bytes, buffers, scratch);
            validation.Execute();
            return GetResult(in validation);
        }

        internal static readonly Unity.Profiling.ProfilerMarker MainThreadWork = new Unity.Profiling.ProfilerMarker("ECSave.Load.ParseSaveData");
        internal static readonly Unity.Profiling.ProfilerMarker PreparationWork = new Unity.Profiling.ProfilerMarker("ECSave.Load.PrepareValidation");

        public IStageRun<SaveDataView> Start(in RawSaveBytes input, StageServices services)
        {
            return new Run(input.Bytes, services.Buffers);
        }

        internal sealed class Run : IStageRun<SaveDataView>
        {
            private readonly ValidationBuffers _scratch;
            private ValidateSaveDataJob _validation;
            private readonly NativeArray<StoredErrorCode> _sectionResult;
            internal PendingEntityTable PendingTable { get; }
            private bool _scheduled;

            internal Run(NativeArray<byte> bytes, BufferScope buffers)
            {
                using var timing = PreparationWork.Auto();
                _scratch = buffers.OwnJobBuffer(new ValidationBuffers());
                _validation = Prepare(bytes, buffers, _scratch, retainRows: true, prepareBatches: true);
                PendingTable = new PendingEntityTable(in _validation);
                if (_scratch.Batches.IsCreated)
                    _sectionResult = buffers.AllocateArray<StoredErrorCode>(1, NativeArrayOptions.UninitializedMemory);
            }

            public JobHandle PendingJobs { get; private set; }
            internal JobHandle EntityTableJobs { get; private set; }
            public Action PendingWork => null;
            public SaveDataView Output { get; private set; }

            internal unsafe void ValidateOnWorker()
            {
                var validation = _validation;
                try { ExecuteValidation(&validation); }
                finally { _scratch.Dispose(); }
                _scheduled = true;
            }

            public StageWait Poll()
            {
                using var measurement = MainThreadWork.Auto();
                if (_scheduled)
                {
                    Output = GetResult(in _validation);
                    return StageWait.None;
                }

                JobHandle pending = ScheduleValidation(out var entityTableJob);
                EntityTableJobs = entityTableJob;
                PendingJobs = _scratch.Dispose(pending);
                _scheduled = true;
                return StageWait.Jobs;
            }

            private JobHandle ScheduleValidation(out JobHandle entityTableJob)
            {
                if (!_scratch.Batches.IsCreated)
                {
                    entityTableJob = _validation.Schedule();
                    return entityTableJob;
                }

                var entityJob = new ValidateEntityTableJob
                {
                    Bytes = _validation.Bytes,
                    Sections = _validation.Sections,
                    Bounds = _validation.Bounds,
                    Scratch = _validation.Scratch,
                    Error = _validation.Error,
                    DerivedCount = _scratch.DerivedCount,
                    Rows = _validation.Rows,
                }.Schedule();
                entityTableJob = entityJob;

                var metaJob = new ValidateSectionMetadataJob
                {
                    Bytes = _validation.Bytes,
                    Sections = _validation.Sections,
                    DerivedCount = _scratch.DerivedCount,
                    EntityError = _validation.Error,
                    Bounds = _validation.Bounds,
                    EntityBits = _validation.Scratch.EntityBits,
                    MembershipBits = _validation.Scratch.MembershipBits,
                    MetaErrors = _scratch.MetaErrors,
                }.Schedule(entityJob);

                var rowsJob = new ValidateSectionRowsJob
                {
                    Bytes = _validation.Bytes,
                    Sections = _validation.Sections,
                    Batches = _scratch.Batches,
                    EntityBits = _validation.Scratch.EntityBits,
                    EntityError = _validation.Error,
                    EntityCount = _validation.Bounds.EntityCount,
                    BatchErrors = _scratch.BatchErrors,
                    BatchAnySet = _scratch.BatchAnySet,
                }.Schedule(_scratch.Batches.Length, 1, entityJob);

                var validation = new FinalizeSectionValidationJob
                {
                    Sections = _validation.Sections,
                    Batches = _scratch.Batches,
                    MetaErrors = _scratch.MetaErrors,
                    BatchErrors = _scratch.BatchErrors,
                    BatchAnySet = _scratch.BatchAnySet,
                    EntityError = _validation.Error,
                    Error = _sectionResult,
                }.Schedule(JobHandle.CombineDependencies(metaJob, rowsJob));
                _validation.Error = _sectionResult;
                return validation;
            }
        }

        [BurstCompile]
        internal static unsafe void ExecuteValidation(ValidateSaveDataJob* validation) => validation->Execute();

        private static SaveDataView GetResult(in ValidateSaveDataJob validation)
        {
            if (!validation.TryGetCompletedView(out var result, out var error))
                throw new PipelineFailureException(error);
            return result;
        }

        private sealed class ValidationBuffers : INativeDisposable
        {
            internal ValidationScratch Arrays;
            internal NativeArray<uint> DerivedCount;
            internal NativeArray<SectionValidationBatch> Batches;
            internal NativeArray<StoredErrorCode> MetaErrors;
            internal NativeArray<StoredErrorCode> BatchErrors;
            internal NativeArray<byte> BatchAnySet;

            public JobHandle Dispose(JobHandle dependency)
            {
                try
                {
                    dependency = Arrays.EntityBits.Dispose(dependency);
                    dependency = Arrays.MembershipBits.Dispose(dependency);
                    if (DerivedCount.IsCreated) dependency = DerivedCount.Dispose(dependency);
                    if (Batches.IsCreated) dependency = Batches.Dispose(dependency);
                    if (MetaErrors.IsCreated) dependency = MetaErrors.Dispose(dependency);
                    if (BatchErrors.IsCreated) dependency = BatchErrors.Dispose(dependency);
                    if (BatchAnySet.IsCreated) dependency = BatchAnySet.Dispose(dependency);
                    return dependency;
                }
                catch
                {
                    dependency.Complete();
                    throw;
                }
            }

            public void Dispose()
            {
                if (Arrays.EntityBits.IsCreated) Arrays.EntityBits.Dispose();
                if (Arrays.MembershipBits.IsCreated) Arrays.MembershipBits.Dispose();
                if (DerivedCount.IsCreated) DerivedCount.Dispose();
                if (Batches.IsCreated) Batches.Dispose();
                if (MetaErrors.IsCreated) MetaErrors.Dispose();
                if (BatchErrors.IsCreated) BatchErrors.Dispose();
                if (BatchAnySet.IsCreated) BatchAnySet.Dispose();
            }
        }

        [BurstCompile]
        internal static unsafe bool ValidateChecksum(byte* bytes, int length, in HeaderInfo header,
            byte* workspace, out StoredErrorCode error) =>
            SaveHeaderValidator.ValidateChecksum(bytes, length, in header, workspace, out error);

        private static unsafe ValidateSaveDataJob Prepare(NativeArray<byte> source, BufferScope buffers, ValidationBuffers scratch,
            bool retainRows = false, bool prepareBatches = false)
        {
            if (!source.IsCreated) throw new PipelineFailureException(StoredErrorCode.BoundsExceeded);
            var bytes = (byte*)NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(source);
            if (!SaveHeaderValidator.ReadHeader(bytes, source.Length, out var header, out var error, requireSupportedFormat: true))
                throw new PipelineFailureException(error);
            if (header.SectionCount > (source.Length - header.SectionsOffset) / SaveFormatConstants.SectionFrameSize)
                throw new PipelineFailureException(StoredErrorCode.BoundsExceeded);

            var sections = buffers.AllocateArray<SectionEntry>(header.SectionCount, NativeArrayOptions.UninitializedMemory);
            if (!SaveSectionReader.ReadSections(bytes, source.Length, in header, sections, out var bounds, out error))
                throw new PipelineFailureException(error);

            using (var workspace = new NativeArray<byte>(Math.Min(source.Length, Checksum.BlockSize),
                Allocator.Persistent, NativeArrayOptions.UninitializedMemory))
            {
                if (!ValidateChecksum(bytes, source.Length, in header, (byte*)workspace.GetUnsafePtr(), out error))
                    throw new PipelineFailureException(error);
            }

            int bitBytes = (bounds.EntityCount + 7) / 8;
            scratch.Arrays.EntityBits = new NativeArray<byte>(bitBytes, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            scratch.Arrays.MembershipBits = new NativeArray<byte>(bitBytes, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            NativeArray<SavedEntityRecord> rows = default;
            if (retainRows)
                using (LoadPreparationPipeline.EntityTableAllocationWork.Auto())
                    rows = buffers.AllocateArray<SavedEntityRecord>(bounds.EntityCount, NativeArrayOptions.UninitializedMemory);
            if (prepareBatches && bounds.EntityCount >= 16_384)
                PrepareValidationBatches(sections, in bounds, scratch);
            return new ValidateSaveDataJob
            {
                Rows = rows,
                Bytes = source,
                Sections = sections,
                Header = header,
                Bounds = bounds,
                Scratch = scratch.Arrays,
                Error = buffers.AllocateArray<StoredErrorCode>(1, NativeArrayOptions.UninitializedMemory),
            };
        }

        private static void PrepareValidationBatches(NativeArray<SectionEntry> sections, in ValidationBounds bounds,
            ValidationBuffers scratch)
        {
            const int batchSize = ValidateSectionRowsJob.RowsPerBatch;
            int totalBatches = 0;
            for (int i = 0; i < sections.Length; i++)
            {
                var section = sections[i];
                switch ((SectionKind)section.Kind)
                {
                    case SectionKind.Component:
                    case SectionKind.Buffer:
                        totalBatches += CountBatches(section.Count, batchSize);
                        if (section.RefFieldCount != 0)
                        {
                            uint valueCount = section.Kind == (ushort)SectionKind.Component ? section.Count : section.TotalElementCount;
                            totalBatches += CountBatches(valueCount, batchSize);
                        }
                        break;
                    case SectionKind.SharedComponent:
                        totalBatches += CountBatches(section.Count, batchSize);
                        break;
                    case SectionKind.FilterMatch:
                        totalBatches += CountBatches((uint)bounds.EntityCount, batchSize);
                        break;
                }
            }
            if (totalBatches == 0) return;

            scratch.DerivedCount = new NativeArray<uint>(1, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            scratch.MetaErrors = new NativeArray<StoredErrorCode>(sections.Length + 1, Allocator.Persistent, NativeArrayOptions.ClearMemory);
            scratch.Batches = new NativeArray<SectionValidationBatch>(totalBatches, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            scratch.BatchErrors = new NativeArray<StoredErrorCode>(totalBatches, Allocator.Persistent, NativeArrayOptions.ClearMemory);
            scratch.BatchAnySet = new NativeArray<byte>(totalBatches, Allocator.Persistent, NativeArrayOptions.ClearMemory);
            int cursor = 0;
            for (int i = 0; i < sections.Length; i++)
            {
                var section = sections[i];
                switch ((SectionKind)section.Kind)
                {
                    case SectionKind.Component:
                    case SectionKind.Buffer:
                        AppendBatches(scratch.Batches, ref cursor, i, ValidationBatchKind.RowIndices, section.Count, batchSize);
                        if (section.RefFieldCount != 0)
                        {
                            uint valueCount = section.Kind == (ushort)SectionKind.Component ? section.Count : section.TotalElementCount;
                            AppendBatches(scratch.Batches, ref cursor, i, ValidationBatchKind.References, valueCount, batchSize);
                        }
                        break;
                    case SectionKind.SharedComponent:
                        AppendBatches(scratch.Batches, ref cursor, i, ValidationBatchKind.RowIndices, section.Count, batchSize);
                        break;
                    case SectionKind.FilterMatch:
                        AppendBatches(scratch.Batches, ref cursor, i, ValidationBatchKind.FilterBits, (uint)bounds.EntityCount, batchSize);
                        break;
                }
            }
        }

        private static int CountBatches(uint total, int batchSize) => total == 0 ? 0 : (int)((total - 1) / (uint)batchSize + 1);

        private static void AppendBatches(NativeArray<SectionValidationBatch> destination, ref int cursor,
            int sectionIndex, ValidationBatchKind kind, uint total, int batchSize)
        {
            for (uint start = 0; start < total; start += (uint)batchSize)
            {
                uint count = System.Math.Min((uint)batchSize, total - start);
                destination[cursor++] = new SectionValidationBatch
                {
                    SectionIndex = sectionIndex,
                    Kind = kind,
                    Start = start,
                    Count = count,
                };
            }
        }
    }
}
