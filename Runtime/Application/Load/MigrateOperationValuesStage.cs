using System;
using System.Collections.Generic;
using ECSave.Application.Diagnostics;
using ECSave.Application.Execution;
using ECSave.Application.Pipeline;
using ECSave.Codec;
using ECSave.Codec.Store;
using ECSave.Dod.Store;
using ECSave.Dod.Validation;
using ECSave.Registration;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;

namespace ECSave.Application.Load
{
    internal sealed class LoadDecodeSections
    {
        internal ResolvedOperationMigrationPaths Paths { get; }
        internal IReadOnlyList<DecodeSectionView> SectionsByType { get; }

        internal LoadDecodeSections(in ResolvedOperationMigrationPaths paths, DecodeSectionView[] sectionsByType)
        {
            Paths = paths;
            SectionsByType = sectionsByType;
        }
    }

    internal sealed class MigrateOperationValuesStage : IStage<ResolvedOperationMigrationPaths, LoadDecodeSections>
    {
        internal static readonly Unity.Profiling.ProfilerMarker MainThreadWork = new Unity.Profiling.ProfilerMarker("ECSave.Load.MigrateOperationValues");

        public IStageRun<LoadDecodeSections> Start(in ResolvedOperationMigrationPaths input, StageServices services)
        {
            using var measurement = MainThreadWork.Auto();
            return new ScheduleMigrationRun(in input, services);
        }

        private unsafe sealed class ScheduleMigrationRun : IStageRun<LoadDecodeSections>
        {
            private readonly ResolvedOperationMigrationPaths _paths;
            private readonly StageServices _services;
            private readonly CompiledRegistryView _registry;
            private readonly BufferScope _buffers;
            private NativeArray<byte>[] _results;
            private NativeArray<byte> _firstScratch, _secondScratch, _source;
            private NativeArray<MigrationOp>.ReadOnly _operations;
            private NativeArray<byte>.ReadOnly _constants;
            private int _sectionIndex, _stepIndex, _valueCount;
            private bool _allScheduled;
            private ErrorBuffer* _stepErrors;
            private RepairBuffer* _stepRepairs;
            private NativeArray<RepairFieldCounter> _repairCounters;
            private IStepMigrationScheduler _completedStep;
            private ulong _stepTypeKey;
            private RepairAggregator _repairs;
            public JobHandle PendingJobs { get; private set; }
            public Action PendingWork => null;
            public LoadDecodeSections Output { get; private set; }

            internal ScheduleMigrationRun(in ResolvedOperationMigrationPaths paths, StageServices services)
            {
                _paths = paths;
                _services = services;
                _registry = services.Registry;
                _buffers = services.Buffers;
            }

            public StageWait Poll()
            {
                using var measurement = MainThreadWork.Auto();
                if (_completedStep != null) CheckCompletedStep();
                if (_allScheduled)
                {
                    ReportRepairs();
                    return StageWait.None;
                }
                if (_results == null)
                {
                    var sectionsByType = new DecodeSectionView[_registry.TypeCount];
                    _results = AllocateMigrationBuffers(sectionsByType, out _firstScratch, out _secondScratch);
                    var migrations = _registry.Migrations;
                    _operations = migrations.Ops.IsCreated ? migrations.Ops : _buffers.AllocateArray<MigrationOp>(0).AsReadOnly();
                    _constants = migrations.Constants.IsCreated ? migrations.Constants : _buffers.AllocateArray<byte>(0).AsReadOnly();
                    Output = new LoadDecodeSections(in _paths, sectionsByType);
                }
                return ScheduleUntilStepCompletes();
            }

            private NativeArray<byte>[] AllocateMigrationBuffers(DecodeSectionView[] sectionsByType,
                out NativeArray<byte> firstScratch, out NativeArray<byte> secondScratch)
            {
                var results = new NativeArray<byte>[_paths.PathBySection.Length];
                int firstScratchLength = 0;
                int secondScratchLength = 0;
                for (int sectionIndex = 0; sectionIndex < results.Length; sectionIndex++)
                {
                    var schemaStatus = _paths.Schemas.Sections[sectionIndex];
                    if (schemaStatus == LoadSchemaStatus.Metadata || schemaStatus == LoadSchemaStatus.Archived) continue;
                    var data = _paths.Schemas.Data;
                    var saved = data.Sections[sectionIndex];
                    if (!_registry.TryFindByTypeKey(saved.TypeKey, out int typeIndex))
                        throw new PipelineFailureException(StoredErrorCode.SchemaNotFound);
                    if (schemaStatus == LoadSchemaStatus.Current)
                    {
                        sectionsByType[typeIndex] = LoadDecodeSectionBuilder.FromSaveData(in data, in saved, _buffers);
                        continue;
                    }

                    var path = _paths.PathBySection[sectionIndex];
                    if (path.Count == 0) throw new PipelineFailureException(StoredErrorCode.MigrationMissing);
                    int valueCount = LoadDecodeSectionBuilder.CountValues(in saved);
                    var current = _registry.Types[typeIndex];
                    int savedLength = MeasureValues(valueCount, (int)saved.ElementSize);
                    int migratedLength = MeasureValues(valueCount, current.ElementSize);
                    var staged = LoadDecodeSectionBuilder.CreateStagingSection(in data, in saved, in current,
                        _registry.Refs, savedLength, migratedLength, _buffers);
                    sectionsByType[typeIndex] = staged;
                    results[sectionIndex] = staged.Bytes.GetSubArray(staged.Section.ValuesOffset, migratedLength);

                    for (int step = 0; step < path.Count - 1; step++)
                    {
                        int length = MeasureValues(valueCount, GetPlan(path.Start + step).DstStride);
                        if ((step & 1) == 0)
                            firstScratchLength = Math.Max(firstScratchLength, length);
                        else
                            secondScratchLength = Math.Max(secondScratchLength, length);
                    }
                }
                firstScratch = _buffers.AllocateArray<byte>(firstScratchLength, NativeArrayOptions.UninitializedMemory);
                secondScratch = _buffers.AllocateArray<byte>(secondScratchLength, NativeArrayOptions.UninitializedMemory);
                return results;
            }

            private StageWait ScheduleUntilStepCompletes()
            {
                bool scheduled = false;
                try
                {
                    for (; _sectionIndex < _results.Length; _sectionIndex++, _stepIndex = 0)
                    {
                        var path = _paths.PathBySection[_sectionIndex];
                        if (path.Count == 0) continue;
                        if (_stepIndex == 0)
                        {
                            var section = _paths.Schemas.Data.Sections[_sectionIndex];
                            _valueCount = LoadDecodeSectionBuilder.CountValues(in section);
                            if (_valueCount == 0) continue;
                            _source = _paths.Schemas.Data.ReadValueBytes(in section, MeasureValues(_valueCount, (int)section.ElementSize));
                        }

                        while (_stepIndex < path.Count)
                        {
                            int planIndex = _paths.PlanIndices[path.Start + _stepIndex];
                            var plan = _registry.Migrations.Plans[planIndex];
                            var scratch = (_stepIndex & 1) == 0 ? _firstScratch : _secondScratch;
                            var destination = _stepIndex == path.Count - 1 ? _results[_sectionIndex] : scratch;
                            _stepIndex++;
                            if (plan.RequiresStep)
                            {
                                ScheduleStep(planIndex, in plan, destination);
                                _source = destination;
                                return StageWait.Jobs;
                            }
                            PendingJobs = new MigrateSectionJob
                            {
                                Source = _source,
                                Destination = destination,
                                Operations = _operations,
                                Constants = _constants,
                                Count = _valueCount,
                                SourceStride = plan.SrcStride,
                                DestinationStride = plan.DstStride,
                                OpStart = plan.OpStart,
                                OpCount = plan.OpCount,
                            }.Schedule(_valueCount, 64, PendingJobs);
                            _source = destination;
                            scheduled = true;
                        }
                    }
                }
                catch
                {
                    PendingJobs.Complete();
                    throw;
                }
                _allScheduled = true;
                if (scheduled) return StageWait.Jobs;
                ReportRepairs();
                return StageWait.None;
            }

            private void ScheduleStep(int planIndex, in MigrationPlan plan, NativeArray<byte> destination)
            {
                var scheduler = _paths.StepSchedulers[planIndex];
                if (_stepErrors == null)
                {
                    _stepErrors = (ErrorBuffer*)NativeArrayUnsafeUtility.GetUnsafePtr(_buffers.AllocateArray<ErrorBuffer>(1));
                    var records = _buffers.AllocateArray<ErrorRecord>(ErrorBuffer.Capacity, NativeArrayOptions.UninitializedMemory);
                    var counts = (int*)NativeArrayUnsafeUtility.GetUnsafePtr(_buffers.AllocateArray<int>(3));
                    *_stepErrors = new ErrorBuffer
                    {
                        Records = (ErrorRecord*)NativeArrayUnsafeUtility.GetUnsafePtr(records),
                        Count = counts,
                        DroppedCount = counts + 1,
                    };
                    _stepRepairs = (RepairBuffer*)NativeArrayUnsafeUtility.GetUnsafePtr(_buffers.AllocateArray<RepairBuffer>(1));
                    _stepRepairs->DroppedCount = counts + 2;
                    int maxFields = 0;
                    foreach (var registered in _paths.StepSchedulers.Values)
                        maxFields = Math.Max(maxFields, registered.SourceFieldPaths.Count);
                    _repairCounters = _buffers.AllocateArray<RepairFieldCounter>(maxFields);
                    _stepRepairs->Counters = (RepairFieldCounter*)NativeArrayUnsafeUtility.GetUnsafePtr(_repairCounters);
                }
                _stepErrors->Reset();
                int fieldCount = scheduler.SourceFieldPaths.Count;
                _stepRepairs->CounterCount = fieldCount;
                *_stepRepairs->DroppedCount = 0;
                for (int field = 0; field < fieldCount; field++)
                    _repairCounters[field] = new RepairFieldCounter { FieldIndex = field };
                var sourceRows = _source.GetSubArray(0, MeasureValues(_valueCount, plan.SrcStride));
                var destinationRows = destination.GetSubArray(0, MeasureValues(_valueCount, plan.DstStride));
                var work = new StepMigrationWork(sourceRows, destinationRows, _valueCount, _services.Options.FixedTypeRepair,
                    new ErrorWriter(_stepErrors), new RepairWriter(_stepRepairs));
                PendingJobs = scheduler.Schedule(in work, PendingJobs);
                _completedStep = scheduler;
                _stepTypeKey = plan.TypeKey;
            }

            private void CheckCompletedStep()
            {
                for (int field = 0; field < _stepRepairs->CounterCount; field++)
                    if (_repairCounters[field].Count != 0)
                        (_repairs ??= new RepairAggregator()).Add(_stepTypeKey, _completedStep.SourceFieldPaths[field], _repairCounters[field].Count);
                if (_stepErrors->WrittenCount != 0)
                {
                    ReportRepairs();
                    var error = _stepErrors->Records[0];
                    var names = error.Detail == 1 ? _completedStep.DestinationFieldPaths : _completedStep.SourceFieldPaths;
                    string field = (uint)error.FieldIndex < (uint)names.Count ? names[error.FieldIndex] : "<unknown>";
                    _services.Diagnostics.AddDiagnostic(new DiagnosticItem(DiagnosticCode.Other,
                        $"Invalid migration value for TypeKey {_stepTypeKey:X16}, field '{field}', row {error.ItemIndex}.",
                        "Review the affected saved value or migration output.", DiagnosticTarget.ForSection("L5")));
                    throw new PipelineFailureException((StoredErrorCode)error.Code);
                }
                _completedStep = null;
            }

            private void ReportRepairs()
            {
                if (_repairs == null) return;
                foreach (var warning in _repairs.ToWarnings()) _services.Diagnostics.AddWarning(in warning);
                _repairs = null;
            }

            private MigrationPlan GetPlan(int pathIndex) => _registry.Migrations.Plans[_paths.PlanIndices[pathIndex]];
        }

        private static int MeasureValues(int count, int stride)
        {
            long length = (long)count * stride;
            if (length > int.MaxValue) throw new PipelineFailureException(StoredErrorCode.LimitExceeded);
            return (int)length;
        }
    }
}
