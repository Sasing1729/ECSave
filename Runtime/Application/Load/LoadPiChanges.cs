using System;
using System.Collections.Generic;
using ECSave.Application.Apply;
using ECSave.Application.Execution;
using Unity.Collections;
using ECSave.Application.Tracking;
using ECSave.Dod.Store;
using ECSave.Dod.Validation;
using Unity.Burst;
using Unity.Collections.LowLevel.Unsafe;
using ECSave.EcsGateway.Managed;
using Unity.Entities;

namespace ECSave.Application.Load
{
    [BurstCompile]
    internal static class LoadPiChanges
    {
        internal static IReadOnlyList<LoadPiChange> Build(EntityManager manager, PiStateManager state,
            PreparedLoad prepared, in ApplyPlan plan)
        {
            var replacements = new HashSet<StoredPersistentId>();
            foreach (var replacement in prepared.Replacements) replacements.Add(replacement.Incoming);

            var changes = new List<LoadPiChange>();
            for (int index = 0; index < plan.Entries.Length; index++)
            {
                var entry = plan.Entries[index];
                if (TryGetSavedChange(prepared, in entry, index, replacements, out var savedId, out var change))
                    changes.Add(change);

                if (entry.Action == PlanAction.Delete &&
                    EcsStructural.TryGetLiveTrackingMarker(manager, entry.Target, out var marker) &&
                    state.TryGetTracked(entry.Target, marker.Slot, marker.Generation, out var binding) && binding.Id != savedId)
                {
                    var action = binding.Id.Kind == StoredPersistentIdKind.AutoAssigned ? LoadPiAction.Release : LoadPiAction.MarkDestroyed;
                    changes.Add(new LoadPiChange(binding.Id, action, index));
                }
            }
            return changes;
        }

        internal static unsafe IReadOnlyList<LoadPiChange> TryBuildWithoutDeletions(PreparedLoad prepared, in ApplyPlan plan,
            BufferScope buffers)
        {
            int length = plan.Entries.Length;
            if (length == 0) return Array.Empty<LoadPiChange>();
            var mapping = prepared.Mapping;
            if (prepared.SavedEntities.Length == length && mapping.State.Length == length &&
                !mapping.KeepRuntimeIdentity.IsCreated &&
                AreMappedUpdates((PlanEntry*)plan.Entries.GetUnsafeReadOnlyPtr(),
                    (SavedEntityRecord*)prepared.SavedEntities.GetUnsafeReadOnlyPtr(),
                    (MappingState*)mapping.State.GetUnsafeReadOnlyPtr(), length))
                return new PlannedPiChanges(prepared.SavedEntities);

            var changes = buffers.AllocateArray<LoadPiChange>(length, NativeArrayOptions.UninitializedMemory);
            int count = 0;
            for (int index = 0; index < plan.Entries.Length; index++)
            {
                var entry = plan.Entries[index];
                if (entry.Action == PlanAction.Delete) return null;
                if (TryGetSavedChange(prepared, in entry, index, null, out _, out var change))
                    changes[count++] = change;
            }
            return new PlannedPiChanges(changes.GetSubArray(0, count).AsReadOnly());
        }

        [BurstCompile]
        internal static unsafe bool AreMappedUpdates(PlanEntry* entries, SavedEntityRecord* saved, MappingState* mapping, int count)
        {
            for (int i = 0; i < count; i++)
            {
                if (entries[i].Action != PlanAction.Update || entries[i].EntityIndex != i ||
                    mapping[i] != MappingState.Mapped || !saved[i].Id.IsValid || saved[i].Exists == 0) return false;
            }
            return true;
        }

        private static bool TryGetSavedChange(PreparedLoad prepared, in PlanEntry entry, int index,
            HashSet<StoredPersistentId> replacements, out StoredPersistentId savedId, out LoadPiChange change)
        {
            change = default;
            savedId = default;
            if (entry.EntityIndex < 0) return false;
            var saved = prepared.SavedEntities[entry.EntityIndex];
            if (prepared.Mapping.KeepRuntimeIdentity.IsCreated &&
                prepared.Mapping.KeepRuntimeIdentity[entry.EntityIndex] != 0) return false;
            savedId = saved.Id;
            var mapping = prepared.Mapping.State[entry.EntityIndex];
            if (!savedId.IsValid || (mapping != MappingState.Mapped && mapping != MappingState.None)) return false;
            if (saved.Exists == 0)
                change = new LoadPiChange(savedId, LoadPiAction.MarkDestroyed, index);
            else if (replacements?.Contains(savedId) != true)
                change = new LoadPiChange(savedId, LoadPiAction.Bind, index);
            else return false;
            return true;
        }
    }
}
