using System.Collections.Generic;
using ECSave.Application.Execution;
using ECSave.Application.Tracking;
using ECSave.Dod.Jobs;
using ECSave.Dod.Store;
using ECSave.Dod.Validation;
using ECSave.EcsGateway.Managed;
using ECSave.EcsGateway.Unmanaged;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;

namespace ECSave.Application.Apply
{
    [BurstCompile]
    internal sealed class ExistingBindingBatch
    {
        private readonly NativeArray<PlanEntry> _entries;
        private readonly NativeArray<PiStateRecord> _expected;
        private readonly NativeArray<byte> _verified;
        private UnsafeHashMap<Entity, int> _targets;
        internal UnsafeHashMap<Entity, int>.ReadOnly Targets => _targets.AsReadOnly();
        private byte _pass;

        private ExistingBindingBatch(NativeArray<PlanEntry> entries, BufferScope buffers, NativeArray<PiStateRecord> ordered)
        {
            _entries = entries;
            _expected = ordered.IsCreated ? ordered : buffers.AllocateArray<PiStateRecord>(entries.Length, NativeArrayOptions.UninitializedMemory);
            _verified = buffers.AllocateArray<byte>(entries.Length);
            _targets = buffers.OwnNative(new UnsafeHashMap<Entity, int>(entries.Length, Allocator.Persistent));
        }

        internal static ExistingBindingBatch TryPrepare(in ApplyPlan plan, NativeArray<SavedEntityRecord>.ReadOnly saved,
            IReadOnlyList<LoadPiChange> changes, IReadOnlyDictionary<StoredPersistentId, PiStateRecord> expected,
            AutoPiBindings start, LoadTrackingProjection tracking, BufferScope buffers)
            => TryPrepareCore(in plan, saved, changes, expected, start, default, tracking, buffers);

        internal static ExistingBindingBatch TryReuseOriginals(in ApplyPlan plan, NativeArray<SavedEntityRecord>.ReadOnly saved,
            IReadOnlyList<LoadPiChange> changes, AutoPiBindings start, PiSlotSnapshot latest,
            LoadTrackingProjection tracking, BufferScope buffers, out ApplyPiStateAndTrackingMarkersStep.PiExpectations? expectations,
            NativeArray<PiStateRecord> originalByRow = default)
        {
            expectations = null;
            int count = plan.Entries.Length;
            if (!latest.IsCreated || count < 128 || saved.Length != count || changes.Count != count) return null;
            var originals = start.CompleteIndex(count);
            if (originals == null) return null;
            var storage = buffers.Own(new BufferScope());
            var batch = TryPrepareCore(in plan, saved, changes, originals, start, latest, tracking, storage, originalByRow);
            if (batch != null)
                expectations = new ApplyPiStateAndTrackingMarkersStep.PiExpectations(originals, 0, count, 0);
            else storage.Dispose();
            return batch;
        }

        private static unsafe ExistingBindingBatch TryPrepareCore(in ApplyPlan plan, NativeArray<SavedEntityRecord>.ReadOnly saved,
            IReadOnlyList<LoadPiChange> changes, IReadOnlyDictionary<StoredPersistentId, PiStateRecord> expected,
            AutoPiBindings start, PiSlotSnapshot latest, LoadTrackingProjection tracking, BufferScope buffers,
            NativeArray<PiStateRecord> ordered = default)
        {
            int count = plan.Entries.Length;
            if (count == 0 || count != saved.Length || count != changes.Count || count != expected.Count) return null;
            bool unchanged = latest.IsCreated && start.IsOriginalSnapshot(latest);
            if (!unchanged || ordered.Length != count) ordered = default;
            var batch = new ExistingBindingBatch(plan.Entries, buffers, ordered);
            if (ordered.IsCreated && tracking?.HasObservedDestruction != true &&
                changes is PlannedPiChanges projected && projected.UpdateRows.IsCreated &&
                projected.UpdateRows.GetUnsafeReadOnlyPtr() == saved.GetUnsafeReadOnlyPtr())
                return IndexOrderedUpdates((PlanEntry*)plan.Entries.GetUnsafeReadOnlyPtr(),
                    (SavedEntityRecord*)saved.GetUnsafeReadOnlyPtr(), null,
                    (PiStateRecord*)ordered.GetUnsafeReadOnlyPtr(), count, ref batch._targets) ? batch : null;
            if (ordered.IsCreated && tracking?.HasObservedDestruction != true && changes is LoadPiChange[] contiguous)
            {
                fixed (LoadPiChange* changeRows = contiguous)
                    return IndexOrderedUpdates((PlanEntry*)plan.Entries.GetUnsafeReadOnlyPtr(),
                        (SavedEntityRecord*)saved.GetUnsafeReadOnlyPtr(), changeRows,
                        (PiStateRecord*)ordered.GetUnsafeReadOnlyPtr(), count, ref batch._targets) ? batch : null;
            }

            var records = batch._expected;
            for (int i = 0; i < count; i++)
            {
                var entry = plan.Entries[i];
                var change = changes[i];
                PiStateRecord original;
                if (ordered.IsCreated) original = ordered[i];
                else if (!expected.TryGetValue(change.Id, out original)) return null;
                if (!MatchesUpdate(i, entry, change, saved[i], original) ||
                    tracking?.MatchesObservedDestruction(in original) == true ||
                    (!unchanged && (latest.IsCreated ? !latest.Matches(in original) :
                        change.Id.Kind == StoredPersistentIdKind.AutoAssigned && !start.Matches(in original))) ||
                    !batch._targets.TryAdd(entry.Target, i)) return null;
                if (!ordered.IsCreated) records[i] = original;
            }
            return batch;
        }

        private static bool MatchesUpdate(int index, in PlanEntry entry, in LoadPiChange change,
            in SavedEntityRecord saved, in PiStateRecord original) =>
            entry.Action == PlanAction.Update && entry.EntityIndex == index && entry.Target != Entity.Null &&
            change.Action == LoadPiAction.Bind && change.EntryIndex == index && change.Id == saved.Id &&
            saved.Exists != 0 && original.Id == change.Id && original.Exists && original.Entity == entry.Target;

        [BurstCompile]
        internal static unsafe bool IndexOrderedUpdates(PlanEntry* entries, SavedEntityRecord* saved,
            LoadPiChange* changes, PiStateRecord* originals, int count, ref UnsafeHashMap<Entity, int> targets)
        {
            for (int i = 0; i < count; i++)
            {
                var change = changes == null ? new LoadPiChange(saved[i].Id, LoadPiAction.Bind, i) : changes[i];
                if (!MatchesUpdate(i, entries[i], change, saved[i], originals[i]) ||
                    !targets.TryAdd(entries[i].Target, i)) return false;
            }
            return true;
        }

        internal bool Matches(EntityManager manager, PiStateManager state)
        {
            if (_pass == byte.MaxValue) return false;
            using var query = EcsQueries.CreateTrackedLoadMappingTargets(manager);
            var verify = new VerifyExistingBindingsJob
            {
                Markers = EcsTypes.GetTrackingMarkerHandle(manager), Slots = state.ReadMappingSlots(),
                Entries = _entries, Targets = Targets, Expected = _expected, Verified = _verified, Pass = ++_pass
            };
            ChunkJob<VerifyExistingBindingsJob>.ScheduleParallel(query, EcsTypes.GetEntityTypeHandle(manager), verify, default).Complete();
            for (int i = 0; i < _verified.Length; i++)
                if (_verified[i] != _pass) return false;
            return true;
        }
    }
}
