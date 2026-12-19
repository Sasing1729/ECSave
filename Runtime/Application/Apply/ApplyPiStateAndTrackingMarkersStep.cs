using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using ECSave.Application.Diagnostics;
using ECSave.Application.Execution;
using ECSave.Application.Tracking;
using ECSave.Dod.Store;
using ECSave.Dod.Validation;
using ECSave.EcsGateway.Managed;
using ECSave.EcsGateway.Unmanaged;
using Unity.Collections;
using Unity.Entities;

namespace ECSave.Application.Apply
{
    internal enum LoadPiAction : byte { Bind, MarkDestroyed, Release }

    internal readonly struct LoadPiChange
    {
        internal readonly StoredPersistentId Id;
        internal readonly LoadPiAction Action;
        internal readonly int EntryIndex;

        internal LoadPiChange(StoredPersistentId id, LoadPiAction action, int entryIndex = -1)
        {
            Id = id;
            Action = action;
            EntryIndex = entryIndex;
        }
    }

    internal sealed class PlannedPiChanges : IReadOnlyList<LoadPiChange>
    {
        private readonly NativeArray<SavedEntityRecord>.ReadOnly _updates;
        private readonly NativeArray<LoadPiChange>.ReadOnly _changes;

        internal PlannedPiChanges(NativeArray<SavedEntityRecord>.ReadOnly updates) => _updates = updates;
        internal PlannedPiChanges(NativeArray<LoadPiChange>.ReadOnly changes) => _changes = changes;

        public int Count => _updates.IsCreated ? _updates.Length : _changes.Length;
        public LoadPiChange this[int index] => _updates.IsCreated
            ? new LoadPiChange(_updates[index].Id, LoadPiAction.Bind, index)
            : _changes[index];

        internal NativeArray<SavedEntityRecord>.ReadOnly UpdateRows => _updates;

        public IEnumerator<LoadPiChange> GetEnumerator()
        {
            for (int i = 0; i < Count; i++) yield return this[i];
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    /// <summary>A5 executes a validated PI plan using one L6 reservation for all changes.</summary>
    internal sealed class ApplyPiStateAndTrackingMarkersStep : IApplyStep
    {
        internal struct MarkerUndo
        {
            internal Entity Entity;
            internal bool HadAlive, HadTracked;
            internal ECSaveTracked Tracked;
        }

        internal readonly struct UndoBuffers
        {
            internal readonly NativeArray<PiStateUndoRecord> Records;
            internal readonly NativeArray<MarkerUndo> Markers;

            internal UndoBuffers(BufferScope buffers, int changeCount)
            {
                using (LoadPiCapacity.UndoAllocationWork.Auto())
                {
                    Records = buffers.AllocateArray<PiStateUndoRecord>(changeCount, NativeArrayOptions.UninitializedMemory);
                    Markers = buffers.AllocateArray<MarkerUndo>(changeCount, NativeArrayOptions.UninitializedMemory);
                }
            }
        }

        private readonly PiStateManager _state;
        private readonly CompiledRegistryView _registry;
        private readonly NativeArray<PlanEntry> _entries;
        private readonly IReadOnlyList<LoadPiChange> _changes;
        private NativeArray<PiStateUndoRecord> _undo;
        private NativeArray<MarkerUndo> _markers;
        private readonly ReplaceProviderPiStep _replace;
        private readonly LoadTrackingProjection _tracking;
        private readonly AutoPiBindings _automaticMappingStart;
        private readonly ExistingBindingBatch _bindings;
        private readonly IReadOnlyDictionary<StoredPersistentId, PiStateRecord> _expected;
        private int _started;
        private bool _replacementStarted;

        private ApplyPiStateAndTrackingMarkersStep(PiStateManager state, NativeArray<PlanEntry> entries, IReadOnlyList<LoadPiChange> changes,
            NativeArray<PiStateUndoRecord> undo, NativeArray<MarkerUndo> markers, ReplaceProviderPiStep replace,
            LoadTrackingProjection tracking, IReadOnlyDictionary<StoredPersistentId, PiStateRecord> expected,
            AutoPiBindings automaticMappingStart, in CompiledRegistryView registry, ExistingBindingBatch bindings)
        {
            _state = state;
            _registry = registry;
            _entries = entries;
            _changes = changes;
            _undo = undo;
            _markers = markers;
            _replace = replace;
            _tracking = tracking;
            _expected = expected;
            _automaticMappingStart = automaticMappingStart;
            _bindings = bindings;
        }

        internal static StepResult Prepare(PiStateManager state, in ApplyPlan plan, IReadOnlyList<LoadPiChange> changes,
            IReadOnlyList<ProviderPiReplacement> replacements, int warnAt, int limit, BufferScope buffers,
            IDiagnosticsSink diagnostics, in CompiledRegistryView registry, out ApplyPiStateAndTrackingMarkersStep step, LoadTrackingProjection tracking = null,
            AutoPiBindings automaticMappingStart = null, PiExpectations? captured = null, UndoBuffers preparedUndo = default,
            ExistingBindingBatch bindings = null)
        {
            step = null;
            var preparation = captured ?? CollectExpectations(changes, replacements, state.TryGet);
            var result = LoadPiCapacity.Prepare(state, preparation.Insertions, preparation.Updates, preparation.Releases,
                warnAt, limit, buffers, diagnostics, out var undo, preparedUndo.Records);
            if (!result.Succeeded) return result;
            var markers = preparedUndo.Markers;
            try
            {
                if (!markers.IsCreated)
                    using (LoadPiCapacity.UndoAllocationWork.Auto())
                        markers = buffers.AllocateArray<MarkerUndo>(changes.Count);
            }
            catch (OutOfMemoryException)
            {
                diagnostics.AddDiagnostic(new DiagnosticItem(DiagnosticCode.Other, "L6 could not reserve tracking marker undo records.",
                    "Review the available memory and PI counts.", DiagnosticTarget.ForSection("L6")));
                return StepResult.Failed(FailureKind.SyncFailed, StoredErrorCode.SyncFailed);
            }
            var replacementUndo = undo.GetSubArray(changes.Count, undo.Length - changes.Count);
            step = new ApplyPiStateAndTrackingMarkersStep(state, plan.Entries, changes, undo.GetSubArray(0, changes.Count), markers,
                new ReplaceProviderPiStep(state, replacements, replacementUndo, tracking), tracking, preparation.Expected, automaticMappingStart,
                in registry, bindings);
            return StepResult.Success;
        }

        internal readonly struct PiExpectations
        {
            internal readonly IReadOnlyDictionary<StoredPersistentId, PiStateRecord> Expected;
            internal readonly int Insertions, Updates, Releases;

            internal PiExpectations(IReadOnlyDictionary<StoredPersistentId, PiStateRecord> expected, int insertions, int updates, int releases)
            {
                Expected = expected;
                Insertions = insertions;
                Updates = updates;
                Releases = releases;
            }
        }

        private delegate bool FindPiRecord(in StoredPersistentId id, out PiStateRecord record);

        internal static PiExpectations CollectExpectations(IReadOnlyList<LoadPiChange> changes, PiSlotSnapshot snapshot)
        {
            var index = snapshot.BuildIndex(liveAutoOnly: false);
            return CollectExpectations(changes, Array.Empty<ProviderPiReplacement>(), Find);

            bool Find(in StoredPersistentId id, out PiStateRecord record) => index.TryGetValue(id, out record);
        }

        private static PiExpectations CollectExpectations(IReadOnlyList<LoadPiChange> changes,
            IReadOnlyList<ProviderPiReplacement> replacements, FindPiRecord find)
        {
            int insertions = 0, updates = 0, releases = 0;
            var expected = new Dictionary<StoredPersistentId, PiStateRecord>(checked(changes.Count + 2 * replacements.Count));
            foreach (var change in changes)
            {
                bool registered = find(change.Id, out var current);
                AddExpected(expected, change.Id, in current);
                if (change.Action == LoadPiAction.Release)
                {
                    if (!registered || change.Id.Kind != StoredPersistentIdKind.AutoAssigned)
                        throw new ArgumentException("A load release requires a registered auto-assigned PI.", nameof(changes));
                    releases++;
                }
                else if (registered) updates++;
                else insertions++;
            }
            foreach (var replacement in replacements)
            {
                AddExpected(expected, replacement.Previous.Id, in replacement.Previous);
                bool registered = find(replacement.Incoming, out var current);
                AddExpected(expected, replacement.Incoming, in current);
                if (registered) updates++;
                else insertions++;
                releases++;
            }
            return new PiExpectations(expected, insertions, updates, releases);
        }

        private static void AddExpected(Dictionary<StoredPersistentId, PiStateRecord> expected, StoredPersistentId id, in PiStateRecord state)
        {
            if (!id.IsValid || !expected.TryAdd(id, state))
                throw new ArgumentException("The A5 plan contains an invalid or repeated PI.");
        }

        internal StepResult ValidateBeforeApply(ApplyContext context)
        {
            using var timing = LoadApplyRunner.Revalidate.Auto();
            if (_bindings?.Matches(context.Manager, _state) == true) return StepResult.Success;
            foreach (var pair in _expected)
            {
                _state.TryGet(pair.Key, out var current);
                var expected = pair.Value;
                if (current.Id != expected.Id || current.Entity != expected.Entity || current.Slot != expected.Slot ||
                    current.Generation != expected.Generation || current.Flags != expected.Flags)
                    return InvalidBinding(context, pair.Key);
            }

            foreach (var change in _changes)
            {
                var current = _expected[change.Id];
                bool observedDestroyed = _tracking?.MatchesObservedDestruction(in current) == true &&
                    !EcsStructural.HasAliveMarker(context.Manager, current.Entity);
                if (_automaticMappingStart != null && change.Id.Kind == StoredPersistentIdKind.AutoAssigned &&
                    change.Action != LoadPiAction.Release && current.Exists && !observedDestroyed &&
                    !_automaticMappingStart.Matches(in current))
                    return InvalidBinding(context, change.Id);
                if (change.Action == LoadPiAction.Bind)
                {
                    var entry = _entries[change.EntryIndex];
                    if (entry.Action == PlanAction.Create && (!current.Exists || observedDestroyed)) continue;
                    if (entry.Action == PlanAction.Update && EcsStructural.IsLiveLoadTarget(context.Manager, entry.Target))
                    {
                        if (current.Exists && !observedDestroyed)
                        {
                            if (MatchesLiveMarker(context.Manager, entry.Target, in current)) continue;
                        }
                        else if (!EcsStructural.TryGetTrackingMarker(context.Manager, entry.Target, out _)) continue;
                    }
                    return InvalidBinding(context, change.Id);
                }

                if (change.Action == LoadPiAction.MarkDestroyed && (!current.Exists || observedDestroyed)) continue;
                if ((uint)change.EntryIndex >= (uint)_entries.Length ||
                    _entries[change.EntryIndex].Action != PlanAction.Delete ||
                    !MatchesLiveMarker(context.Manager, _entries[change.EntryIndex].Target, in current))
                    return InvalidBinding(context, change.Id);
            }
            return _replace.ValidateBeforeApply(context);
        }

        internal static bool MatchesLiveMarker(EntityManager manager, Entity entity, in PiStateRecord binding) =>
            binding.Exists && binding.Entity == entity && EcsStructural.EntityExists(manager, entity) &&
            EcsStructural.TryGetLiveTrackingMarker(manager, entity, out var marker) &&
            binding.Slot == marker.Slot && binding.Generation == marker.Generation;

        internal static StepResult InvalidBinding(ApplyContext context, StoredPersistentId id)
        {
            context.Diagnostics.AddDiagnostic(new DiagnosticItem(DiagnosticCode.InvalidMapping,
                "The PI binding no longer matches the load plan.", "Retry Load with the current entity mapping.",
                DiagnosticTarget.ForPersistentId(new PersistentId(id))));
            return StepResult.Failed(FailureKind.ValidationFailed, StoredErrorCode.MappingInvalid);
        }

        public StepResult Apply(ApplyContext context)
        {
            using var timing = LoadApplyRunner.Bind.Auto();
            if (_bindings?.Matches(context.Manager, _state) == true) return StepResult.Success;
            for (int i = 0; i < _changes.Count; i++)
            {
                var change = _changes[i];
                _state.TryGet(change.Id, out var original);
                _undo[i] = default;
                _markers[i] = default;
                _started = i + 1;
                switch (change.Action)
                {
                    case LoadPiAction.Bind:
                        Bind(context, i, in change, in original);
                        break;
                    case LoadPiAction.MarkDestroyed:
                        if (!_state.TrySetDestroyedForLoad(change.Id)) throw new InvalidOperationException("The PI tombstone could not be recorded.");
                        _undo[i] = new PiStateUndoRecord { Id = change.Id, Original = original };
                        break;
                    case LoadPiAction.Release:
                        if (!_state.TryRelease(in original)) throw new InvalidOperationException("The PI could not be released.");
                        _undo[i] = new PiStateUndoRecord { Id = change.Id, Original = original };
                        break;
                    default:
                        throw new InvalidOperationException("The PI action is invalid.");
                }
            }
            _replacementStarted = true;
            return _replace.Apply(context);
        }

        private void Bind(ApplyContext context, int index, in LoadPiChange change, in PiStateRecord original)
        {
            var entity = ApplyPlan.ResolveValueTarget(_entries, change.EntryIndex);
            if (!EcsStructural.EntityExists(context.Manager, entity))
                throw new InvalidOperationException("A PI binding requires a live entity.");
            bool hadTracked = EcsStructural.TryGetTrackingMarker(context.Manager, entity, out var tracked);
            if (hadTracked && (!original.Exists || original.Entity != entity || original.Slot != tracked.Slot ||
                original.Generation != tracked.Generation))
                throw new InvalidOperationException("The target already has a different tracking marker.");
            bool hadAlive = EcsStructural.HasAliveMarker(context.Manager, entity);
            bool observedDestruction = _tracking?.MatchesObservedDestruction(in original) == true;
            bool collectOnDestroy = original.Id.IsValid && change.Id.Kind == StoredPersistentIdKind.AutoAssigned &&
                (!original.Exists || observedDestruction) &&
                TrackingCollectionPolicy.ShouldCollect(context.Manager, entity, in _registry);
            if (observedDestruction)
            {
                if (!_state.TryMarkDestroyed(original.Entity, original.Slot, original.Generation))
                    throw new InvalidOperationException("The observed destruction could not be applied before rebinding the PI.");
                _undo[index] = new PiStateUndoRecord { Id = change.Id, Original = original };
            }
            if (!_state.TryRegister(change.Id, entity, collectOnDestroy, out var binding))
                throw new InvalidOperationException("The PI could not be bound to its target.");
            _undo[index] = new PiStateUndoRecord { Id = change.Id, Original = original };
            _markers[index] = new MarkerUndo { Entity = entity, HadAlive = hadAlive, HadTracked = hadTracked, Tracked = tracked };
            EcsStructural.EnsureTrackingMarkers(context.Manager, in context.Section, entity, binding.Slot, binding.Generation);
        }

        public void Undo(ApplyContext context)
        {
            Exception failure = null;
            if (_replacementStarted)
            {
                try { _replace.Undo(context); }
                catch (Exception error) { failure = error; }
            }
            for (int i = _started - 1; i >= 0; i--)
            {
                var undo = _undo[i];
                if (!undo.Id.IsValid) continue;
                try
                {
                    if (!_state.RestoreAfterLoad(in undo.Id, in undo.Original))
                        throw new InvalidOperationException("The original PI could not be restored.");
                }
                catch (Exception error) { failure ??= error; }
                var marker = _markers[i];
                if (marker.Entity == Entity.Null) continue;
                try { EcsStructural.RestoreTrackingMarkers(context.Manager, in context.Section, marker.Entity,
                    marker.HadAlive, marker.HadTracked, marker.Tracked); }
                catch (Exception error) { failure ??= error; }
            }
            if (failure != null) ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }
}
