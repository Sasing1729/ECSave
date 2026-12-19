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
    internal sealed class DecodeLoadGroupedValuesStage : IStage<PreparedLoad, PreparedLoad>
    {
        private readonly IReadOnlyList<IKernelScheduler> _schedulers;

        internal DecodeLoadGroupedValuesStage(IReadOnlyList<IKernelScheduler> schedulers) => _schedulers = schedulers;

        internal static readonly Unity.Profiling.ProfilerMarker MainThreadWork = new Unity.Profiling.ProfilerMarker("ECSave.Load.DecodeLoadGroupedValues");

        public IStageRun<PreparedLoad> Start(in PreparedLoad input, StageServices services)
        {
            using var measurement = MainThreadWork.Auto();
            return new Run(input, services, _schedulers);
        }

        private unsafe sealed class Run : IStageRun<PreparedLoad>
        {
            private readonly PreparedLoad _input;
            private readonly StageServices _services;
            private readonly IReadOnlyList<IKernelScheduler> _schedulers;
            private NativeArray<byte>[] _staged;
            private NativeArray<ErrorRecord> _errorRecords;
            private ErrorBuffer* _errors;

            internal Run(PreparedLoad input, StageServices services, IReadOnlyList<IKernelScheduler> schedulers)
            {
                _input = input;
                _services = services;
                _schedulers = schedulers;
            }

            public JobHandle PendingJobs { get; private set; }
            public Action PendingWork => null;
            public PreparedLoad Output { get; private set; }

            public StageWait Poll()
            {
                using var measurement = MainThreadWork.Auto();
                if (_staged != null)
                {
                    if (_errors->WrittenCount != 0)
                    {
                        var failure = _errorRecords[0];
                        _services.Diagnostics.AddDiagnostic(new DiagnosticItem(DiagnosticCode.Other,
                            $"Grouped value decode failed for type {failure.TypeIndex}, item {failure.ItemIndex}.",
                            "Review the affected saved value.", DiagnosticTarget.ForSection("L5")));
                        throw new PipelineFailureException((StoredErrorCode)failure.Code);
                    }
                    Output = new PreparedLoad(_input.SavedEntities, in _input.Mapping, _input.Replacements, _input.Values,
                        _input.UsesAutomaticMapping, _staged, _input.BaseStateApplyCheck, _input.Delta, _input.SingletonGroups);
                    return StageWait.None;
                }

                var sections = _input.Values.SectionsByType;
                try
                {
                    for (int index = 0; index < sections.Count; index++)
                    {
                        var source = sections[index];
                        var kind = (SectionKind)source.Section.Kind;
                        if (kind != SectionKind.SharedComponent && kind != SectionKind.ChunkComponent) continue;
                        Schedule(index, in source);
                    }
                }
                catch
                {
                    PendingJobs.Complete();
                    throw;
                }
                if (_staged != null) return StageWait.Jobs;
                Output = _input;
                return StageWait.None;
            }

            private void Schedule(int index, in DecodeSectionView source)
            {
                if (!source.TryGetGroupedValueCount(out int count)) throw new PipelineFailureException(StoredErrorCode.SectionMalformed);
                var buffers = _services.Buffers;
                if (_staged == null)
                {
                    _staged = new NativeArray<byte>[_input.Values.SectionsByType.Count];
                    _errorRecords = buffers.AllocateArray<ErrorRecord>(ErrorBuffer.Capacity, NativeArrayOptions.UninitializedMemory);
                    var counters = (int*)NativeArrayUnsafeUtility.GetUnsafePtr(buffers.AllocateArray<int>(2));
                    _errors = (ErrorBuffer*)NativeArrayUnsafeUtility.GetUnsafePtr(buffers.AllocateArray<ErrorBuffer>(1));
                    *_errors = new ErrorBuffer { Records = (ErrorRecord*)NativeArrayUnsafeUtility.GetUnsafePtr(_errorRecords),
                        Count = counters, DroppedCount = counters + 1 };
                }
                var type = _services.Registry.Types[index];
                var values = buffers.AllocateArray<byte>(checked(type.RuntimeSize * count));
                _staged[index] = values;
                var context = new GroupedValueDecodeContext { Type = type, Source = source, Destination = values,
                    RepairMode = FixedValueRepairPolicy.Fail, Errors = new ErrorWriter(_errors) };
                var args = new SectionArgs { Context = &context, Count = count, TypeIndex = type.TypeIndex, SectionIndex = index };
                PendingJobs = _schedulers[index].ScheduleDecode(in args, PendingJobs);
            }
        }
    }
}
