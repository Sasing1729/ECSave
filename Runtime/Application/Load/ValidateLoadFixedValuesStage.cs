using System;
using System.Collections.Generic;
using ECSave.Application.Diagnostics;
using ECSave.Application.Pipeline;
using ECSave.Codec;
using ECSave.Codec.Store;
using ECSave.Dod.Store;
using ECSave.Registration;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;

namespace ECSave.Application.Load
{
    internal sealed class ValidateLoadFixedValuesStage : IStage<LoadDecodeSections, LoadDecodeSections>
    {
        private readonly IReadOnlyList<IKernelScheduler> _schedulersByType;

        internal ValidateLoadFixedValuesStage(IReadOnlyList<IKernelScheduler> schedulersByType) =>
            _schedulersByType = schedulersByType ?? throw new ArgumentNullException(nameof(schedulersByType));

        internal static readonly Unity.Profiling.ProfilerMarker MainThreadWork = new Unity.Profiling.ProfilerMarker("ECSave.Load.ValidateLoadFixedValues");

        public IStageRun<LoadDecodeSections> Start(in LoadDecodeSections input, StageServices services)
        {
            using var measurement = MainThreadWork.Auto();
            return new ValidateSectionsRun(input, services, _schedulersByType);
        }

        private unsafe sealed class ValidateSectionsRun : IStageRun<LoadDecodeSections>
        {
            private readonly LoadDecodeSections _input;
            private readonly StageServices _services;
            private readonly IReadOnlyList<IKernelScheduler> _schedulersByType;
            private readonly List<(TypeDescriptor Type, TypeLayout Layout, NativeArray<RepairFieldCounter> Counters)> _repairs = new();
            private NativeArray<ErrorRecord> _errorRecords;
            private ErrorBuffer* _errors;
            private bool _scheduled;

            public JobHandle PendingJobs { get; private set; }
            public Action PendingWork => null;
            public LoadDecodeSections Output { get; private set; }

            internal ValidateSectionsRun(LoadDecodeSections input, StageServices services, IReadOnlyList<IKernelScheduler> schedulersByType)
            {
                _input = input;
                _services = services;
                _schedulersByType = schedulersByType;
            }

            public StageWait Poll()
            {
                using var measurement = MainThreadWork.Auto();
                if (_scheduled)
                {
                    ReportValidation();
                    return StageWait.None;
                }

                var sectionsByType = new DecodeSectionView[_input.SectionsByType.Count];
                var saveData = _input.Paths.Schemas.Data;
                try
                {
                    for (int typeIndex = 0; typeIndex < sectionsByType.Length; typeIndex++)
                    {
                        var section = _input.SectionsByType[typeIndex];
                        sectionsByType[typeIndex] = section;
                        if (!section.Bytes.IsCreated) continue;
                        var type = _services.Registry.Types[typeIndex];
                        if (!HasFixedFields(in type)) continue;
                        int valueCount = LoadDecodeSectionBuilder.CountValues(in section.Section);
                        if (valueCount == 0) continue;
                        var scheduler = _schedulersByType[typeIndex];
                        if (scheduler is not IFixedValueStagingScheduler validator)
                            throw new InvalidOperationException($"Missing fixed value validation for type {type.TypeKey:X16}.");

                        if (section.Bytes.Equals(saveData.SectionBytes))
                        {
                            int length = checked(valueCount * type.ElementSize);
                            var staging = LoadDecodeSectionBuilder.CreateStagingSection(in saveData, in section.Section,
                                in type, _services.Registry.Refs, length, length, _services.Buffers);
                            NativeArray<byte>.Copy(section.Bytes, section.Section.ValuesOffset, staging.Bytes, staging.Section.ValuesOffset, length);
                            section = staging;
                            sectionsByType[typeIndex] = staging;
                        }
                        ScheduleValidation(validator, scheduler.Layout, in type, in section, valueCount);
                    }
                }
                catch
                {
                    PendingJobs.Complete();
                    throw;
                }
                if (_errors == null)
                {
                    Output = _input;
                    return StageWait.None;
                }
                var paths = _input.Paths;
                Output = new LoadDecodeSections(in paths, sectionsByType);
                _scheduled = true;
                return StageWait.Jobs;
            }

            private bool HasFixedFields(in TypeDescriptor type)
            {
                for (int i = 0; i < type.FieldCount; i++)
                {
                    var field = _services.Registry.Fields[type.FieldStart + i];
                    if (IsFixedField((FieldCode)field.Code)) return true;
                }
                return false;
            }

            private void ScheduleValidation(IFixedValueStagingScheduler scheduler, TypeLayout layout, in TypeDescriptor type,
                in DecodeSectionView section, int valueCount)
            {
                var buffers = _services.Buffers;
                if (_errors == null)
                {
                    _errorRecords = buffers.AllocateArray<ErrorRecord>(ErrorBuffer.Capacity, NativeArrayOptions.UninitializedMemory);
                    var errorCounts = (int*)NativeArrayUnsafeUtility.GetUnsafePtr(buffers.AllocateArray<int>(2));
                    _errors = (ErrorBuffer*)NativeArrayUnsafeUtility.GetUnsafePtr(buffers.AllocateArray<ErrorBuffer>(1));
                    *_errors = new ErrorBuffer
                    {
                        Records = (ErrorRecord*)NativeArrayUnsafeUtility.GetUnsafePtr(_errorRecords),
                        Count = errorCounts,
                        DroppedCount = errorCounts + 1,
                    };
                }

                var counters = buffers.AllocateList<RepairFieldCounter>();
                for (int fieldIndex = 0; fieldIndex < layout.Fields.Length; fieldIndex++)
                    if (IsFixedField(layout.Fields[fieldIndex].Code))
                        counters.Add(new RepairFieldCounter { TypeIndex = type.TypeIndex, FieldIndex = fieldIndex });
                var repairCounters = counters.AsArray();
                var repairBuffer = (RepairBuffer*)NativeArrayUnsafeUtility.GetUnsafePtr(buffers.AllocateArray<RepairBuffer>(1));
                *repairBuffer = new RepairBuffer
                {
                    Counters = (RepairFieldCounter*)NativeArrayUnsafeUtility.GetUnsafePtr(repairCounters),
                    CounterCount = repairCounters.Length,
                    DroppedCount = (int*)NativeArrayUnsafeUtility.GetUnsafePtr(buffers.AllocateArray<int>(1)),
                };
                _repairs.Add((type, layout, repairCounters));

                var validation = new FixedValueValidationContext
                {
                    Bytes = section.Bytes,
                    ValuesOffset = section.Section.ValuesOffset,
                    ElementSize = type.ElementSize,
                    RepairMode = _services.Options.FixedTypeRepair,
                    Errors = new ErrorWriter(_errors),
                    Repairs = new RepairWriter(repairBuffer),
                };
                var args = new SectionArgs { Context = &validation, Count = valueCount, TypeIndex = type.TypeIndex };
                PendingJobs = scheduler.ScheduleFixedValueValidation(in args, PendingJobs);
            }

            private void ReportValidation()
            {
                var aggregator = new RepairAggregator();
                foreach (var section in _repairs)
                    foreach (var counter in section.Counters)
                        if (counter.Count != 0)
                            aggregator.Add(section.Type.TypeKey, section.Layout.Fields[counter.FieldIndex].Path, counter.Count);
                foreach (var warning in aggregator.ToWarnings()) _services.Diagnostics.AddWarning(in warning);

                if (_errors->WrittenCount == 0) return;
                var error = _errorRecords[0];
                _services.Diagnostics.AddDiagnostic(new DiagnosticItem(DiagnosticCode.Other,
                    $"Invalid fixed value for type {error.TypeIndex}, field {error.FieldIndex}, row {error.ItemIndex}.",
                    "Review the affected saved value.", DiagnosticTarget.ForSection("L5")));
                throw new PipelineFailureException((StoredErrorCode)error.Code);
            }

            private static bool IsFixedField(FieldCode code) => code == FieldCode.FixedString || code == FieldCode.FixedList;
        }
    }
}
