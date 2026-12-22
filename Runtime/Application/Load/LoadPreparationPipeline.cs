using System;
using System.Collections.Generic;
using ECSave.Application.Apply;
using ECSave.Application.Execution;
using ECSave.Application.Pipeline;
using ECSave.Application.Registry;
using ECSave.Application.Tracking;
using ECSave.Dod.Store;
using ECSave.Dod.Validation;
using ECSave.Registration;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using Unity.Jobs;
using Unity.Profiling;

namespace ECSave.Application.Load
{
    [BurstCompile]
    internal sealed class PreparedLoad
    {
        internal readonly NativeArray<SavedEntityRecord>.ReadOnly SavedEntities;
        internal readonly MappingTable Mapping;
        internal readonly IReadOnlyList<ProviderPiReplacement> Replacements;
        internal readonly LoadDecodeSections Values;
        internal readonly bool UsesAutomaticMapping;
        internal readonly NativeArray<byte>[] GroupedRuntimeValues;
        internal readonly IBaseStateApplyCheck BaseStateApplyCheck;
        internal readonly PreparedDeltaLoad Delta;
        internal readonly LoadSingletonBindings[] SingletonGroups;

        internal PreparedLoad(NativeArray<SavedEntityRecord>.ReadOnly savedEntities, in MappingTable mapping,
            IReadOnlyList<ProviderPiReplacement> replacements, LoadDecodeSections values, bool usesAutomaticMapping,
            NativeArray<byte>[] groupedRuntimeValues = null, IBaseStateApplyCheck baseStateApplyCheck = null,
            PreparedDeltaLoad delta = null, LoadSingletonBindings[] singletonGroups = null)
        {
            SavedEntities = savedEntities;
            Mapping = mapping;
            Replacements = replacements;
            Values = values;
            UsesAutomaticMapping = usesAutomaticMapping;
            GroupedRuntimeValues = groupedRuntimeValues;
            BaseStateApplyCheck = baseStateApplyCheck;
            Delta = delta;
            SingletonGroups = singletonGroups;
        }

        internal unsafe LoadValueApplyPlan PrepareComponentAndBufferValues(IReadOnlyList<IKernelScheduler> schedulersByType,
            FixedTypeRepairMode repairMode, BufferScope buffers, UnsafeHashMap<Entity, int>.ReadOnly updateTargets = default)
        {
            var sections = new List<LoadValueSection>();
            for (int index = 0; index < Values.SectionsByType.Count; index++)
            {
                var source = Values.SectionsByType[index];
                var kind = (SectionKind)source.Section.Kind;
                if (kind != SectionKind.Component && kind != SectionKind.Buffer) continue;
                sections.Add(new LoadValueSection(index, in source, schedulersByType[index]));
                if (updateTargets.IsCreated && !CoversAllRows(&source, SavedEntities.Length))
                    updateTargets = default;
            }

            var exists = buffers.AllocateArray<byte>(SavedEntities.Length, NativeArrayOptions.UninitializedMemory);
            if (exists.Length != 0)
                CopyExists((SavedEntityRecord*)SavedEntities.GetUnsafeReadOnlyPtr(), (byte*)exists.GetUnsafePtr(), exists.Length);
            return new LoadValueApplyPlan(sections, Mapping.RuntimeEntityOf.AsReadOnly(), exists.AsReadOnly(), repairMode, updateTargets);
        }

        [BurstCompile]
        internal static unsafe bool CoversAllRows(DecodeSectionView* source, int count) =>
            source->CoversEveryEntityInOrder(count);

        [BurstCompile]
        internal static unsafe void CopyExists(SavedEntityRecord* saved, byte* exists, int count)
        {
            for (int i = 0; i < count; i++) exists[i] = saved[i].Exists;
        }
    }

    internal sealed class PreparedDeltaLoad
    {
        internal readonly NativeArray<int>.ReadOnly BaseSlots;
        internal readonly NativeParallelHashSet<Entity>.ReadOnly ProtectedEntities;
        internal readonly Func<int, int, bool> PrefabHasType;
        internal readonly Func<ApplyPlan, IApplyStep> PrepareCreation;
        internal readonly IApplyStep RebindPrefab;
        internal readonly IBaseStateApplyCheck PrefabGenerationCheck;

        internal PreparedDeltaLoad(NativeArray<int>.ReadOnly baseSlots, NativeParallelHashSet<Entity>.ReadOnly protectedEntities,
            Func<int, int, bool> prefabHasType, Func<ApplyPlan, IApplyStep> prepareCreation, IApplyStep rebindPrefab = null,
            IBaseStateApplyCheck prefabGenerationCheck = null)
        {
            BaseSlots = baseSlots;
            ProtectedEntities = protectedEntities;
            PrefabHasType = prefabHasType;
            PrepareCreation = prepareCreation;
            RebindPrefab = rebindPrefab;
            PrefabGenerationCheck = prefabGenerationCheck;
        }
    }

    internal interface ILoadDeltaPlanner
    {
        void Read(in SaveDataView data, NativeArray<SavedEntityRecord>.ReadOnly entities);
        bool Skip(int entityIndex);
        Entity FindTarget(int entityIndex);
        bool IncludesNewTarget(int entityIndex, Entity target);
        PreparedDeltaLoad Complete(in MappingTable mapping, LoadDecodeSections saved, out LoadDecodeSections effective);
    }

    internal static class LoadPreparationPipeline
    {
        internal static readonly ProfilerMarker MappingWork = new ProfilerMarker("ECSave.Load.Mapping");
        internal static readonly ProfilerMarker MappingSetupWork = new ProfilerMarker("ECSave.Load.MappingSetup");
        internal static readonly ProfilerMarker EntityTableAllocationWork = new ProfilerMarker("ECSave.Load.EntityTableAllocation");

        internal static IStage<LoadReadRequest, PreparedLoad> Create(ushort gameDataVersion, byte[] worldIdentityUtf8,
            LockSchemaLayouts history, IReadOnlyList<IKernelScheduler> schedulersByType, EntityManager manager,
            PiStateManager state, LoadStartSnapshot snapshot, Func<StoredPersistentId, Entity> provider = null,
            IReadOnlyDictionary<(ulong TypeKey, Bytes16 From, Bytes16 To), IStepMigrationScheduler> migrationSchedulers = null,
            ILoadDeltaPlanner delta = null, string migrationScope = null)
        {
            var valueStages = Pipeline.Pipeline.Begin(new MigrateOperationValuesStage())
                .Then(new ValidateLoadFixedValuesStage(schedulersByType));
            var mapping = new LoadMappingPreparation(snapshot, provider == null && delta == null);
            return Pipeline.Pipeline.Begin(new ReadAndParseSaveDataStage(mapping))
                .Then(new CheckLoadSchemasStage(gameDataVersion, worldIdentityUtf8, history))
                .Then(new ResolveOperationMigrationPathsStage(migrationSchedulers))
                .Then(new ResolveMappingsAndPrepareValues(manager, state, snapshot, provider, valueStages, delta,
                    history ?? LockSchemaLayouts.Generated, migrationScope, mapping))
                .Then(new DecodeLoadGroupedValuesStage(schedulersByType));
        }

        private sealed class ResolveMappingsAndPrepareValues : IStage<ResolvedOperationMigrationPaths, PreparedLoad>
        {
            private readonly EntityManager _manager;
            private readonly PiStateManager _state;
            private readonly LoadStartSnapshot _snapshot;
            private readonly Func<StoredPersistentId, Entity> _provider;
            private readonly IStage<ResolvedOperationMigrationPaths, LoadDecodeSections> _valueStages;
            private readonly ILoadDeltaPlanner _delta;
            private readonly LockSchemaLayouts _history;
            private readonly string _migrationScope;
            private readonly LoadMappingPreparation _mappingPreparation;

            internal ResolveMappingsAndPrepareValues(EntityManager manager, PiStateManager state,
                LoadStartSnapshot snapshot, Func<StoredPersistentId, Entity> provider,
                IStage<ResolvedOperationMigrationPaths, LoadDecodeSections> valueStages, ILoadDeltaPlanner delta,
                LockSchemaLayouts history, string migrationScope, LoadMappingPreparation mappingPreparation)
            {
                _manager = manager;
                _state = state ?? throw new ArgumentNullException(nameof(state));
                _snapshot = snapshot ?? throw new ArgumentNullException(nameof(snapshot));
                _provider = provider;
                _valueStages = valueStages;
                _delta = delta;
                _history = history;
                _migrationScope = migrationScope;
                _mappingPreparation = mappingPreparation;
            }

            public IStageRun<PreparedLoad> Start(in ResolvedOperationMigrationPaths input, StageServices services)
            {
                using var timing = MappingSetupWork.Auto();
                return new Run(this, in input, services);
            }

            private sealed class Run : IStageRun<PreparedLoad>
            {
                private readonly ResolveMappingsAndPrepareValues _stage;
                private readonly ResolvedOperationMigrationPaths _input;
                private readonly StageServices _services;
                private NativeArray<SavedEntityRecord>.ReadOnly _saved;
                private HashSet<StoredPersistentId> _savedIds;
                private MappingTable _mapping;
                private IReadOnlyList<ProviderPiReplacement> _replacements;
                private LoadMappingValidation.AutomaticMapping _automatic;
                private AutomaticMappingSnapshot _bindingSnapshot;
                private LoadSingletonBindings[] _singletonGroups;
                private Dictionary<ulong, int> _selectedLegacyRows;
                private IStageRun<LoadDecodeSections> _values;
                private JobHandle _mappingJobs;
                private bool _mappingCaptureStarted;
                private bool _rowsReady;

                internal Run(ResolveMappingsAndPrepareValues stage, in ResolvedOperationMigrationPaths input, StageServices services)
                {
                    _stage = stage;
                    _input = input;
                    _services = services;
                }

                private bool UsesAutomaticMapping => _stage._provider == null && _stage._delta == null &&
                    (_singletonGroups?.Length ?? 0) == 0;

                public JobHandle PendingJobs => _values != null ? _values.PendingJobs : _mappingJobs;
                public Action PendingWork => _bindingSnapshot != null && _mappingCaptureStarted ? null :
                    _bindingSnapshot != null ? ResolveCapturedBindings :
                    _values == null ? ReadEntityTable : _values.PendingWork;
                public PreparedLoad Output { get; private set; }

                public StageWait Poll()
                {
                    if (!_rowsReady)
                    {
                        if (!_stage._mappingPreparation.CanPrepareInline(_input.Schemas.Data,
                            _input.Schemas.BaseStateApplyCheck != null, _stage._history)) return StageWait.Offload;
                        ReadEntityTable();
                    }
                    if (_values == null)
                    {
                        if (!_mapping.State.IsCreated)
                        {
                            if (_bindingSnapshot != null)
                            {
                                if (!_mappingCaptureStarted)
                                {
                                    _mappingCaptureStarted = true;
                                    if (_bindingSnapshot.BeginCapture(_stage._manager, _stage._state, out _mappingJobs))
                                        return StageWait.Jobs;
                                    using (MappingWork.Auto())
                                    {
                                        if (!FinishCapturedMapping()) return StageWait.Offload;
                                    }
                                }
                                else
                                {
                                    bool pendingMore;
                                    using (MappingWork.Auto())
                                    {
                                        pendingMore = _bindingSnapshot.CompleteCapture(out _mappingJobs);
                                        if (!pendingMore && !FinishCapturedMapping()) return StageWait.Offload;
                                    }
                                    if (pendingMore) return StageWait.Jobs;
                                }
                            }
                            else
                            {
                                using var timing = MappingWork.Auto();
                                if (!TryFinishMapping()) return StageWait.NextFrame;
                            }
                        }
                        _values = _stage._valueStages.Start(in _input, _services);
                    }

                    StageWait wait = _values.Poll();
                    if (wait == StageWait.None)
                    {
                        using var timing = MappingSetupWork.Auto();
                        var effective = LoadDecodeSectionBuilder.SelectLegacySingletonRows(
                            _values.Output, _selectedLegacyRows, _services.Buffers);
                        var delta = _stage._delta?.Complete(in _mapping, effective, out effective);
                        Output = new PreparedLoad(_saved, in _mapping, _replacements, effective, _stage._provider == null,
                            baseStateApplyCheck: _input.Schemas.BaseStateApplyCheck, delta: delta, singletonGroups: _singletonGroups);
                    }
                    return wait;
                }

                private void ReadEntityTable()
                {
                    var data = _input.Schemas.Data;
                    foreach (var section in data.Sections)
                        if (section.Kind == (ushort)SectionKind.BaseSource && _stage._delta == null)
                            throw new PipelineFailureException(StoredErrorCode.FeatureMismatch);
                    _saved = data.ValidatedRows;
                    if (_saved.Length != data.EntityCount) throw new PipelineFailureException(StoredErrorCode.SectionMalformed);
                    _singletonGroups = data.Header.FormatVersion >= SaveFormatConstants.ExistingSingletonFormatVersion
                        ? LoadSingletonBindings.Read(in data)
                        : LegacySingletonMigration.Plan(in data, _services.Registry, _saved,
                            _stage._history.LegacySingletonApprovals, _stage._migrationScope, _services.Diagnostics,
                            out _selectedLegacyRows);
                    if (data.Header.FormatVersion >= SaveFormatConstants.ExistingSingletonFormatVersion &&
                        _stage._history.SingletonConditionApprovals.Length != 0)
                        for (int i = 0; i < _singletonGroups.Length; i++)
                            _singletonGroups[i] = _singletonGroups[i].WithApprovedCondition(_services.Registry,
                                _stage._history.SingletonConditionApprovals, _stage._migrationScope);
                    LoadSingletonBindings.RequireRecordedBindings(in data, _services.Registry, _singletonGroups, _services.Diagnostics);
                    if (!UsesAutomaticMapping) _stage._mappingPreparation.DiscardCandidate();
                    _stage._snapshot.IndexCapturedInputs(UsesAutomaticMapping && _input.Schemas.BaseStateApplyCheck == null);
                    if (UsesAutomaticMapping)
                    {
                        if (_saved.Length > LoadMappingValidation.AutomaticMapping.MaximumRowsPerBatch)
                            _bindingSnapshot = _stage._mappingPreparation.TakeCandidate() ??
                                new AutomaticMappingSnapshot(_saved, _stage._snapshot, _services.Buffers);
                        else CollectSavedIds();
                    }
                    _rowsReady = true;
                }

                private void CollectSavedIds()
                {
                    if (!LoadMappingValidation.TryCollectSavedIds(_saved, out _savedIds, out _))
                        throw new PipelineFailureException(StoredErrorCode.PiDuplicate);
                }

                private bool FinishCapturedMapping()
                {
                    _mappingCaptureStarted = false;
                    if (!_bindingSnapshot.TryGetCompleteMapping(out _mapping)) return false;
                    _bindingSnapshot = null;
                    _replacements = Array.Empty<ProviderPiReplacement>();
                    return true;
                }

                private void ResolveCapturedBindings()
                {
                    if (_bindingSnapshot.TryResolve(_services.Diagnostics, out _mapping))
                        _replacements = Array.Empty<ProviderPiReplacement>();
                    else CollectSavedIds();
                    _bindingSnapshot = null;
                }

                private bool TryFinishMapping()
                {
                    var saved = _saved;
                    if (UsesAutomaticMapping)
                    {
                        _automatic ??= new LoadMappingValidation.AutomaticMapping(_stage._manager, _stage._state,
                            _stage._snapshot, saved, _savedIds, _services.Buffers, _services.Diagnostics);
                        if (!_automatic.ProcessNextBatch()) return false;
                        _mapping = _automatic.Mapping;
                        _replacements = Array.Empty<ProviderPiReplacement>();
                        _automatic = null;
                        _savedIds = null;
                        return true;
                    }

                    var data = _input.Schemas.Data;
                    _stage._delta?.Read(in data, saved);
                    var result = LoadMappingValidation.Resolve(_stage._manager, _stage._state, saved, _stage._provider, _stage._snapshot,
                        _services.Buffers, _services.Diagnostics, out _mapping, out _replacements, _stage._delta,
                        _singletonGroups, _services.Registry);
                    if (result.ErrorCode is StoredErrorCode error) throw new PipelineFailureException(error);
                    return true;
                }
            }
        }
    }
}
