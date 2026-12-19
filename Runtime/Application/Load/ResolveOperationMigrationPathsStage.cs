using System;
using System.Collections.Generic;
using ECSave.Application.Execution;
using ECSave.Application.Pipeline;
using ECSave.Dod.Store;
using ECSave.Registration;
using Unity.Collections;
using Unity.Jobs;

namespace ECSave.Application.Load
{
    internal readonly struct MigrationPathRange
    {
        internal readonly int Start;
        internal readonly int Count;

        internal MigrationPathRange(int start, int count)
        {
            Start = start;
            Count = count;
        }
    }

    internal readonly struct ResolvedOperationMigrationPaths
    {
        internal readonly CheckedLoadSchemas Schemas;
        internal readonly NativeArray<MigrationPathRange>.ReadOnly PathBySection;
        internal readonly NativeArray<int>.ReadOnly PlanIndices;
        internal readonly IReadOnlyDictionary<int, IStepMigrationScheduler> StepSchedulers;

        internal ResolvedOperationMigrationPaths(in CheckedLoadSchemas schemas, NativeArray<MigrationPathRange>.ReadOnly pathBySection,
            NativeArray<int>.ReadOnly planIndices, IReadOnlyDictionary<int, IStepMigrationScheduler> stepSchedulers = null)
        {
            Schemas = schemas;
            PathBySection = pathBySection;
            PlanIndices = planIndices;
            StepSchedulers = stepSchedulers;
        }
    }

    internal sealed class ResolveOperationMigrationPathsStage : IStage<CheckedLoadSchemas, ResolvedOperationMigrationPaths>
    {
        private readonly IReadOnlyDictionary<(ulong TypeKey, Bytes16 From, Bytes16 To), IStepMigrationScheduler> _schedulers;

        internal ResolveOperationMigrationPathsStage(
            IReadOnlyDictionary<(ulong TypeKey, Bytes16 From, Bytes16 To), IStepMigrationScheduler> schedulers = null) =>
            _schedulers = schedulers;

        internal static readonly Unity.Profiling.ProfilerMarker MainThreadWork = new Unity.Profiling.ProfilerMarker("ECSave.Load.ResolveOperationMigrationPaths");

        public IStageRun<ResolvedOperationMigrationPaths> Start(in CheckedLoadSchemas input, StageServices services)
        {
            using var measurement = MainThreadWork.Auto();
            return new ResolvePathsRun(in input, in services.Registry, services.Buffers, _schedulers);
        }

        private sealed class ResolvePathsRun : IStageRun<ResolvedOperationMigrationPaths>
        {
            private readonly CheckedLoadSchemas _schemas;
            private readonly CompiledRegistryView _registry;
            private readonly BufferScope _buffers;
            private readonly IReadOnlyDictionary<(ulong TypeKey, Bytes16 From, Bytes16 To), IStepMigrationScheduler> _schedulers;

            internal ResolvePathsRun(in CheckedLoadSchemas schemas, in CompiledRegistryView registry, BufferScope buffers,
                IReadOnlyDictionary<(ulong TypeKey, Bytes16 From, Bytes16 To), IStepMigrationScheduler> schedulers)
            {
                _schemas = schemas;
                _registry = registry;
                _buffers = buffers;
                _schedulers = schedulers;
            }

            public JobHandle PendingJobs => default;
            public Action PendingWork => null;
            public ResolvedOperationMigrationPaths Output { get; private set; }

            public StageWait Poll()
            {
                using var measurement = MainThreadWork.Auto();
                var pathBySection = _buffers.AllocateArray<MigrationPathRange>(_schemas.Sections.Length);
                var planIndices = _buffers.AllocateList<int>();
                Dictionary<int, IStepMigrationScheduler> resolvedSteps = null;
                using var sectionPath = new NativeList<int>(Allocator.Temp);
                for (int sectionIndex = 0; sectionIndex < _schemas.Sections.Length; sectionIndex++)
                {
                    if (_schemas.Sections[sectionIndex] != LoadSchemaStatus.Historical) continue;
                    var saved = _schemas.Data.Sections[sectionIndex];
                    if (!_registry.TryFindByTypeKey(saved.TypeKey, out int typeIndex))
                        throw new PipelineFailureException(StoredErrorCode.SchemaNotFound);

                    var current = _registry.Types[typeIndex];
                    if (!_registry.Migrations.TryBuildChain(saved.TypeKey, saved.SchemaHash, current.SchemaHash, sectionPath) ||
                        !HasMatchingStrides(_registry.Migrations.Plans, sectionPath, (int)saved.ElementSize, current.ElementSize))
                        throw new PipelineFailureException(StoredErrorCode.MigrationMissing);

                    foreach (int planIndex in sectionPath)
                    {
                        var plan = _registry.Migrations.Plans[planIndex];
                        if (!plan.RequiresStep) continue;
                        if (_schedulers == null || !_schedulers.TryGetValue((plan.TypeKey, plan.FromSchemaHash, plan.ToSchemaHash), out var scheduler))
                            throw new PipelineFailureException(StoredErrorCode.MigrationMissing);
                        resolvedSteps ??= new Dictionary<int, IStepMigrationScheduler>();
                        resolvedSteps.TryAdd(planIndex, scheduler);
                    }
                    pathBySection[sectionIndex] = new MigrationPathRange(planIndices.Length, sectionPath.Length);
                    planIndices.AddRange(sectionPath.AsArray());
                }
                Output = new ResolvedOperationMigrationPaths(in _schemas, pathBySection.AsReadOnly(),
                    planIndices.AsArray().AsReadOnly(), resolvedSteps);
                return StageWait.None;
            }
        }

        private static bool HasMatchingStrides(NativeArray<MigrationPlan>.ReadOnly plans, NativeList<int> path,
            int savedStride, int currentStride)
        {
            int stride = savedStride;
            foreach (int planIndex in path)
            {
                var plan = plans[planIndex];
                if (plan.SrcStride != stride) return false;
                stride = plan.DstStride;
            }
            return stride == currentStride;
        }
    }
}
