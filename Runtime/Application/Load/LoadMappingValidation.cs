using System;
using System.Collections.Generic;
using System.Diagnostics;
using ECSave.Application.Apply;
using ECSave.Application.Diagnostics;
using ECSave.Application.Execution;
using ECSave.Application.Pipeline;
using ECSave.Application.Tracking;
using ECSave.Dod.Store;
using ECSave.Dod.Validation;
using ECSave.EcsGateway.Managed;
using Unity.Collections;
using Unity.Entities;

namespace ECSave.Application.Load
{
    internal struct LoadMappingCandidate
    {
        public Entity Target;
        public bool FromProvider;
    }

    /// <summary>Validates the L4 candidates after selecting the mapping source and before constructing an apply plan.</summary>
    internal static class LoadMappingValidation
    {
        internal static StepResult Resolve(EntityManager manager, PiStateManager state,
            NativeArray<SavedEntityRecord>.ReadOnly saved, Func<StoredPersistentId, Entity> provider,
            LoadStartSnapshot start, BufferScope buffers, IDiagnosticsSink diagnostics,
            out MappingTable mapping, out IReadOnlyList<ProviderPiReplacement> replacements, ILoadDeltaPlanner delta = null,
            LoadSingletonBindings[] singletonGroups = null, CompiledRegistryView registry = default)
        {
            if (start == null) throw new ArgumentNullException(nameof(start));
            var tracking = start.Tracking;
            using var storage = new NativeArray<LoadMappingCandidate>(saved.Length, Allocator.Temp);
            var candidates = storage;
            int nextGroup = 0;
            for (int i = 0; i < saved.Length; i++)
            {
                if (singletonGroups != null && nextGroup < singletonGroups.Length && singletonGroups[nextGroup].EntityIndex == i)
                {
                    nextGroup++;
                    continue;
                }
                var id = saved[i].Id;
                if (!id.IsValid) continue;
                if (delta?.Skip(i) == true) continue;
                if (provider == null)
                {
                    if (TryGetLiveBinding(manager, state, id, tracking, out var existing))
                        candidates[i] = new LoadMappingCandidate { Target = existing.Entity };
                    else if (tracking != null && tracking.TryGetDerived(id, out var projected))
                        candidates[i] = new LoadMappingCandidate { Target = projected };
                    else if (delta != null)
                        candidates[i] = new LoadMappingCandidate { Target = delta.FindTarget(i) };
                    continue;
                }
                try { candidates[i] = new LoadMappingCandidate { Target = provider(id), FromProvider = true }; }
                catch (Exception error)
                {
                    mapping = default;
                    replacements = Array.Empty<ProviderPiReplacement>();
                    return Fail(diagnostics, id, $"The mapping provider failed. {error.Message}");
                }
            }
            return Validate(manager, state, saved, candidates.AsReadOnly(), start, buffers, diagnostics,
                out mapping, out replacements, delta, singletonGroups, registry);
        }

        internal static StepResult Validate(EntityManager manager, PiStateManager state,
            NativeArray<SavedEntityRecord>.ReadOnly saved, NativeArray<LoadMappingCandidate>.ReadOnly candidates,
            LoadStartSnapshot start, BufferScope buffers, IDiagnosticsSink diagnostics,
            out MappingTable mapping, out IReadOnlyList<ProviderPiReplacement> replacements, ILoadDeltaPlanner delta = null,
            LoadSingletonBindings[] singletonGroups = null, CompiledRegistryView registry = default)
        {
            if (start == null) throw new ArgumentNullException(nameof(start));
            mapping = default;
            replacements = Array.Empty<ProviderPiReplacement>();
            if (candidates.Length != saved.Length) throw new ArgumentException("L4 requires one candidate per saved entity.", nameof(candidates));

            if (!TryCollectSavedIds(saved, out var savedIds, out var duplicate))
                return Fail(diagnostics, duplicate, "The PI appears more than once in SaveData.", StoredErrorCode.PiDuplicate);

            using var eligible = EcsQueries.CreateLoadMappingTargets(manager);
            var validation = new Validation(manager, state, start, saved, savedIds, buffers, diagnostics, delta,
                singletonGroups?.Length > 0);
            int nextGroup = 0;
            for (int i = 0; i < saved.Length; i++)
            {
                var result = singletonGroups != null && nextGroup < singletonGroups.Length && singletonGroups[nextGroup].EntityIndex == i
                    ? validation.ValidateSingletonRow(i, singletonGroups[nextGroup++], eligible, in registry)
                    : validation.ValidateRow(i, candidates[i], eligible);
                if (!result.Succeeded) return result;
            }
            validation.PublishWarnings();
            mapping = validation.Mapping;
            replacements = validation.Replacements;
            return StepResult.Success;
        }

        internal static bool TryCollectSavedIds(NativeArray<SavedEntityRecord>.ReadOnly saved, out HashSet<StoredPersistentId> ids,
            out StoredPersistentId duplicate)
        {
            ids = new HashSet<StoredPersistentId>(saved.Length);
            foreach (var entry in saved)
                if (entry.Id.IsValid && !ids.Add(entry.Id))
                {
                    duplicate = entry.Id;
                    return false;
                }
            duplicate = default;
            return true;
        }

        internal sealed class AutomaticMapping
        {
            internal const int MaximumRowsPerBatch = 2_048;
            private static readonly long BatchBudgetTicks = Math.Max(1, Stopwatch.Frequency * 3 / 4_000);
            private readonly EntityManager _manager;
            private readonly PiStateManager _state;
            private readonly LoadTrackingProjection _tracking;
            private readonly NativeArray<SavedEntityRecord>.ReadOnly _saved;
            private readonly Validation _validation;
            private int _nextRow;

            internal AutomaticMapping(EntityManager manager, PiStateManager state, LoadStartSnapshot start,
                NativeArray<SavedEntityRecord>.ReadOnly saved, HashSet<StoredPersistentId> savedIds, BufferScope buffers, IDiagnosticsSink diagnostics)
            {
                _manager = manager;
                _state = state;
                _tracking = start.Tracking;
                _saved = saved;
                _validation = new Validation(manager, state, start, saved, savedIds, buffers, diagnostics, null);
            }

            internal MappingTable Mapping => _validation.Mapping;

            internal bool ProcessNextBatch()
            {
                long start = Stopwatch.GetTimestamp();
                using var eligible = EcsQueries.CreateLoadMappingTargets(_manager);
                int end = _nextRow + Math.Min(_saved.Length - _nextRow, MaximumRowsPerBatch);
                while (_nextRow < end)
                {
                    int index = _nextRow++;
                    var id = _saved[index].Id;
                    var candidate = default(LoadMappingCandidate);
                    var live = default(PiStateRecord);
                    if (id.IsValid)
                    {
                        if (TryGetLiveBinding(_manager, _state, id, _tracking, out var existing))
                        {
                            candidate.Target = existing.Entity;
                            live = existing;
                        }
                        else if (_tracking != null && _tracking.TryGetDerived(id, out var projected))
                            candidate.Target = projected;
                    }
                    var result = _validation.ValidateRow(index, candidate, eligible, live);
                    if (result.ErrorCode is StoredErrorCode error) throw new PipelineFailureException(error);
                    if ((_nextRow & 15) == 0 && Stopwatch.GetTimestamp() - start >= BatchBudgetTicks && _nextRow < _saved.Length)
                        return false;
                }
                if (_nextRow < _saved.Length) return false;
                _validation.PublishWarnings();
                return true;
            }
        }

        private sealed class Validation
        {
            private readonly EntityManager _manager;
            private readonly PiStateManager _state;
            private readonly LoadStartSnapshot _start;
            private readonly NativeArray<SavedEntityRecord>.ReadOnly _saved;
            private readonly HashSet<StoredPersistentId> _savedIds;
            private readonly HashSet<Entity> _claimed;
            private readonly List<int> _outOfRegion = new List<int>();
            private readonly IDiagnosticsSink _diagnostics;
            private readonly ILoadDeltaPlanner _delta;
            private NativeArray<Entity> _targets;
            private NativeArray<MappingState> _states;
            private NativeArray<byte> _keepRuntimeIdentity;

            internal Validation(EntityManager manager, PiStateManager state, LoadStartSnapshot start,
                NativeArray<SavedEntityRecord>.ReadOnly saved, HashSet<StoredPersistentId> savedIds, BufferScope buffers,
                IDiagnosticsSink diagnostics, ILoadDeltaPlanner delta, bool hasSingletonGroups = false)
            {
                _manager = manager;
                _state = state;
                _start = start;
                _saved = saved;
                _savedIds = savedIds;
                _diagnostics = diagnostics;
                _delta = delta;
                _claimed = new HashSet<Entity>(savedIds.Count);
                _targets = buffers.AllocateArray<Entity>(saved.Length);
                _states = buffers.AllocateArray<MappingState>(saved.Length);
                if (hasSingletonGroups) _keepRuntimeIdentity = buffers.AllocateArray<byte>(saved.Length);
            }

            internal MappingTable Mapping => new MappingTable
            {
                RuntimeEntityOf = _targets, State = _states, KeepRuntimeIdentity = _keepRuntimeIdentity,
            };
            internal List<ProviderPiReplacement> Replacements { get; } = new List<ProviderPiReplacement>();

            internal StepResult ValidateSingletonRow(int index, LoadSingletonBindings group, EntityQuery eligible,
                in CompiledRegistryView registry)
            {
                var id = _saved[index].Id;
                var tracking = _start.Tracking;
                Entity persistentTarget = Entity.Null;
                if (id.IsValid)
                {
                    if (TryGetLiveBinding(_manager, _state, id, tracking, out var live))
                    {
                        if (id.Kind == StoredPersistentIdKind.AutoAssigned && !_start.MatchesAutoBinding(in live))
                            return ChangedAutomaticBinding(_diagnostics, id);
                        persistentTarget = live.Entity;
                    }
                    else if (tracking != null && tracking.TryGetDerived(id, out var projected))
                        persistentTarget = projected;
                    else if (_delta != null) persistentTarget = _delta.FindTarget(index);
                }

                var target = group.Resolve(_manager, in registry, in id, persistentTarget, _diagnostics);
                if (persistentTarget != Entity.Null)
                    return ValidateRow(index, new LoadMappingCandidate { Target = target }, eligible);

                if (!EcsQueries.MatchesArchetype(eligible, target) || !_claimed.Add(target))
                    return Fail(_diagnostics, id, $"The singleton target {target} is ineligible or already mapped.");
                _targets[index] = target;
                _keepRuntimeIdentity[index] = 1;
                _states[index] = _start.Contains(target) ? MappingState.Mapped : MappingState.OutOfRegion;
                if (_states[index] == MappingState.OutOfRegion) _outOfRegion.Add(index);
                return StepResult.Success;
            }

            internal StepResult ValidateRow(int index, LoadMappingCandidate candidate, EntityQuery eligible,
                PiStateRecord? resolvedBinding = null)
            {
                var row = _saved[index];
                if (_delta?.Skip(index) == true)
                {
                    _states[index] = MappingState.Skipped;
                    return StepResult.Success;
                }
                var tracking = _start.Tracking;
                var entity = candidate.Target;
                if (!candidate.FromProvider && row.Id.Kind == StoredPersistentIdKind.AutoAssigned)
                {
                    var binding = resolvedBinding.GetValueOrDefault();
                    bool live = resolvedBinding.HasValue ? binding.Id.IsValid : TryGetLiveBinding(_manager, _state, row.Id, tracking, out binding);
                    if (live ? !_start.MatchesAutoBinding(in binding) || binding.Entity != entity : entity != Entity.Null)
                        return ChangedAutomaticBinding(_diagnostics, row.Id);
                }
                if (entity == Entity.Null)
                {
                    if (candidate.FromProvider && row.Id.IsValid && TryGetLiveBinding(_manager, _state, row.Id, tracking, out var existing))
                        return Fail(_diagnostics, row.Id, $"The provider reported no target, but the PI is already bound to {existing.Entity}.");
                    return StepResult.Success;
                }
                if (!row.Id.IsValid) return Fail(_diagnostics, row.Id, "A logical entity cannot map to an existing entity.");
                if (!EcsQueries.MatchesArchetype(eligible, entity))
                    return Fail(_diagnostics, row.Id, $"The mapped entity {entity} is not an eligible live entity.");
                if (!_claimed.Add(entity)) return Fail(_diagnostics, row.Id, $"More than one saved PI maps to {entity}.");
                _targets[index] = entity;
                if (!_start.Contains(entity) && _delta?.IncludesNewTarget(index, entity) != true)
                {
                    _states[index] = MappingState.OutOfRegion;
                    _outOfRegion.Add(index);
                    return StepResult.Success;
                }
                if (resolvedBinding is PiStateRecord liveBinding && liveBinding.Id.IsValid)
                {
                    if (EcsStructural.TryGetTrackingMarker(_manager, entity, out var marker) &&
                        (marker.Slot != liveBinding.Slot || marker.Generation != liveBinding.Generation))
                        return Fail(_diagnostics, row.Id, $"The existing PI binding of {entity} conflicts with this mapping.");
                }
                else
                {
                    if (!ProviderPiReplacements.TryResolve(_manager, _state, entity, row.Id, row.Exists != 0,
                        candidate.FromProvider, _savedIds, out var replacement, tracking))
                        return Fail(_diagnostics, row.Id, $"The existing PI binding of {entity} conflicts with this mapping.");
                    if (replacement.Incoming.IsValid) Replacements.Add(replacement);
                }
                _states[index] = MappingState.Mapped;
                return StepResult.Success;
            }

            internal void PublishWarnings()
            {
                foreach (int index in _outOfRegion)
                    WarnOutsideRegion(_diagnostics, _targets[index], _saved[index].Id);
            }
        }

        internal static StepResult ChangedAutomaticBinding(IDiagnosticsSink diagnostics, StoredPersistentId id) =>
            Fail(diagnostics, id, "The automatic PI binding changed after Load started.");

        internal static void WarnOutsideRegion(IDiagnosticsSink diagnostics, Entity target, StoredPersistentId id) =>
            diagnostics.AddWarning(new WarningItem(WarningCode.OutOfRegionMapping, WarningSeverity.RecommendedFix,
                $"The mapping to {target} is outside the restoration region.", Describe(id),
                "Review the restoration region."));

        private static bool TryGetLiveBinding(EntityManager manager, PiStateManager state, StoredPersistentId id,
            LoadTrackingProjection tracking, out PiStateRecord binding)
        {
            return state.TryGet(id, out binding) && binding.Exists && binding.Entity != Entity.Null &&
                tracking?.MatchesObservedDestruction(in binding) != true &&
                EcsStructural.IsLiveLoadTarget(manager, binding.Entity);
        }

        internal static void RevalidateSingletonTargets(EntityManager manager, PiStateManager state, PreparedLoad load,
            in CompiledRegistryView registry, IDiagnosticsSink diagnostics)
        {
            if (load.SingletonGroups == null) return;
            using var eligible = EcsQueries.CreateLoadMappingTargets(manager);
            foreach (var group in load.SingletonGroups)
            {
                int index = group.EntityIndex;
                if (load.Mapping.State[index] != MappingState.Mapped) continue;
                var id = load.SavedEntities[index].Id;
                Entity original = load.Mapping.RuntimeEntityOf[index];
                bool keepRuntimeId = load.Mapping.KeepRuntimeIdentity[index] != 0;
                Entity persistentTarget = Entity.Null;
                if (id.IsValid && TryGetLiveBinding(manager, state, id, null, out var live))
                    persistentTarget = live.Entity;
                else if (!keepRuntimeId && id.Kind == StoredPersistentIdKind.Derived)
                    persistentTarget = original;
                else if (!keepRuntimeId)
                {
                    Fail(diagnostics, id, "The persistent identity of the singleton target changed before apply.");
                    throw new PipelineFailureException(StoredErrorCode.MappingInvalid);
                }
                var current = group.Resolve(manager, in registry, in id, persistentTarget, diagnostics);
                if (current != original || !EcsQueries.MatchesArchetype(eligible, current))
                {
                    Fail(diagnostics, id, "The singleton restore target changed before apply.");
                    throw new PipelineFailureException(StoredErrorCode.MappingInvalid);
                }
            }
        }

        private static string Describe(StoredPersistentId id) => $"{id.Kind}:{id.IdentityType:X16}:{id.High:X16}{id.Low:X16}";

        private static StepResult Fail(IDiagnosticsSink diagnostics, StoredPersistentId id, string reason, StoredErrorCode code = StoredErrorCode.MappingInvalid)
        {
            diagnostics.AddDiagnostic(new DiagnosticItem(code == StoredErrorCode.PiDuplicate ? DiagnosticCode.DuplicatePersistentId : DiagnosticCode.InvalidMapping,
                $"L4 mapping failed. {reason}", "Review the Load mapping.",
                id.IsValid ? DiagnosticTarget.ForPersistentId(new PersistentId(id)) : DiagnosticTarget.ForSection("L4")));
            return StepResult.Failed(FailureKind.ValidationFailed, code);
        }
    }
}
