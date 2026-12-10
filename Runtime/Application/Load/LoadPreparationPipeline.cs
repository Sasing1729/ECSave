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
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Profiling;

namespace ECSave.Application.Load
{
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

        internal LoadValueApplyPlan PrepareComponentAndBufferValues(IReadOnlyList<IKernelScheduler> schedulersByType,
            FixedTypeRepairMode repairMode, BufferScope buffers)
        {
            var sections = new List<LoadValueSection>();
            for (int index = 0; index < Values.SectionsByType.Count; index++)
            {
                var source = Values.SectionsByType[index];
                var kind = (SectionKind)source.Section.Kind;
                if (kind != SectionKind.Component && kind != SectionKind.Buffer) continue;
                sections.Add(new LoadValueSection(index, in source, schedulersByType[index]));
            }

            var exists = buffers.AllocateArray<byte>(SavedEntities.Length, NativeArrayOptions.UninitializedMemory);
            for (int index = 0; index < exists.Length; index++) exists[index] = SavedEntities[index].Exists;
            return new LoadValueApplyPlan(sections, Mapping.RuntimeEntityOf.AsReadOnly(), exists.AsReadOnly(), repairMode);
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

        internal static IStage<LoadReadRequest, PreparedLoad> Create(ushort gameDataVersion, byte[] worldIdentityUtf8,
            LockSchemaLayouts history, IReadOnlyList<IKernelScheduler> schedulersByType, EntityManager manager,
            PiStateManager state, LoadStartSnapshot snapshot, Func<StoredPersistentId, Entity> provider = null,
            IReadOnlyDictionary<(ulong TypeKey, Bytes16 From, Bytes16 To), IStepMigrationScheduler> migrationSchedulers = null,
            ILoadDeltaPlanner delta = null, string migrationScope = null)
        {
            var valueStages = Pipeline.Pipeline.Begin(new MigrateOperationValuesStage())
                .Then(new ValidateLoadFixedValuesStage(schedulersByType));
            return Pipeline.Pipeline.Begin(new ReadSaveDataStage())
                .Then(new ParseSaveDataStage())
                .Then(new CheckLoadSchemasStage(gameDataVersion, worldIdentityUtf8, history))
                .Then(new ResolveOperationMigrationPathsStage(migrationSchedulers))
                .Then(new ResolveMappingsAndPrepareValues(manager, state, snapshot, provider, valueStages, delta,
                    history ?? LockSchemaLayouts.Generated, migrationScope))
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

            internal ResolveMappingsAndPrepareValues(EntityManager manager, PiStateManager state,
                LoadStartSnapshot snapshot, Func<StoredPersistentId, Entity> provider,
                IStage<ResolvedOperationMigrationPaths, LoadDecodeSections> valueStages, ILoadDeltaPlanner delta,
                LockSchemaLayouts history, string migrationScope)
            {
                _manager = manager;
                _state = state ?? throw new ArgumentNullException(nameof(state));
                _snapshot = snapshot ?? throw new ArgumentNullException(nameof(snapshot));
                _provider = provider;
                _valueStages = valueStages;
                _delta = delta;
                _history = history;
                _migrationScope = migrationScope;
            }

            public IStageRun<PreparedLoad> Start(in ResolvedOperationMigrationPaths input, StageServices services)
                => new Run(this, in input, services);

            private sealed class Run : IStageRun<PreparedLoad>
            {
                private readonly ResolveMappingsAndPrepareValues _stage;
                private readonly ResolvedOperationMigrationPaths _input;
                private readonly StageServices _services;
                private readonly NativeArray<SavedEntityRecord> _saved;
                private HashSet<StoredPersistentId> _savedIds;
                private MappingTable _mapping;
                private IReadOnlyList<ProviderPiReplacement> _replacements;
                private LoadMappingValidation.AutomaticMapping _automatic;
                private LoadSingletonBindings[] _singletonGroups;
                private Dictionary<ulong, int> _selectedLegacyRows;
                private IStageRun<LoadDecodeSections> _values;
                private bool _rowsReady;

                internal Run(ResolveMappingsAndPrepareValues stage, in ResolvedOperationMigrationPaths input, StageServices services)
                {
                    _stage = stage;
                    _input = input;
                    _services = services;
                    var data = input.Schemas.Data;
                    _saved = services.Buffers.AllocateArray<SavedEntityRecord>(data.EntityCount, NativeArrayOptions.UninitializedMemory);
                }

                private bool UsesBatchedMapping => _stage._provider == null && _stage._delta == null &&
                    (_singletonGroups?.Length ?? 0) == 0;

                public JobHandle PendingJobs => _values?.PendingJobs ?? default;
                public Action PendingWork => _values == null ? ReadEntityTable : _values.PendingWork;
                public PreparedLoad Output { get; private set; }

                public StageWait Poll()
                {
                    if (!_rowsReady) return StageWait.Offload;
                    if (_values == null)
                    {
                        using (MappingWork.Auto())
                            if (!TryFinishMapping()) return StageWait.NextFrame;
                        _values = _stage._valueStages.Start(in _input, _services);
                    }

                    StageWait wait = _values.Poll();
                    if (wait == StageWait.None)
                    {
                        var effective = LoadDecodeSectionBuilder.SelectLegacySingletonRows(
                            _values.Output, _selectedLegacyRows, _services.Buffers);
                        var delta = _stage._delta?.Complete(in _mapping, effective, out effective);
                        Output = new PreparedLoad(_saved.AsReadOnly(), in _mapping, _replacements, effective, _stage._provider == null,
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
                    if (!data.TryReadEntities(_saved)) throw new PipelineFailureException(StoredErrorCode.SectionMalformed);
                    _singletonGroups = data.Header.FormatVersion == SaveFormatConstants.ExistingSingletonFormatVersion
                        ? LoadSingletonBindings.Read(in data)
                        : LegacySingletonMigration.Plan(in data, _services.Registry, _saved.AsReadOnly(),
                            _stage._history.LegacySingletonApprovals, _stage._migrationScope, _services.Diagnostics,
                            out _selectedLegacyRows);
                    if (data.Header.FormatVersion == SaveFormatConstants.ExistingSingletonFormatVersion &&
                        _stage._history.SingletonConditionApprovals.Length != 0)
                        for (int i = 0; i < _singletonGroups.Length; i++)
                            _singletonGroups[i] = _singletonGroups[i].WithApprovedCondition(_services.Registry,
                                _stage._history.SingletonConditionApprovals, _stage._migrationScope);
                    LoadSingletonBindings.RequireRecordedBindings(in data, _services.Registry, _singletonGroups, _services.Diagnostics);
                    _stage._snapshot.IndexCapturedInputs();
                    if (UsesBatchedMapping && !LoadMappingValidation.TryCollectSavedIds(_saved.AsReadOnly(), out _savedIds, out _))
                        throw new PipelineFailureException(StoredErrorCode.PiDuplicate);
                    _rowsReady = true;
                }

                private bool TryFinishMapping()
                {
                    var saved = _saved.AsReadOnly();
                    if (UsesBatchedMapping)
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
