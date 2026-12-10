using System.Collections.Generic;
using ECSave.Application.Apply;
using ECSave.Application.Tracking;
using ECSave.Dod.Store;
using ECSave.EcsGateway.Managed;
using Unity.Entities;

namespace ECSave.Application.Load
{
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
                AppendSavedChange(prepared, in entry, index, replacements, changes, out var savedId);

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

        internal static IReadOnlyList<LoadPiChange> TryBuildWithoutDeletions(PreparedLoad prepared, in ApplyPlan plan)
        {
            var changes = new List<LoadPiChange>(plan.Entries.Length);
            for (int index = 0; index < plan.Entries.Length; index++)
            {
                var entry = plan.Entries[index];
                if (entry.Action == PlanAction.Delete) return null;
                AppendSavedChange(prepared, in entry, index, null, changes, out _);
            }
            return changes;
        }

        private static void AppendSavedChange(PreparedLoad prepared, in PlanEntry entry, int index,
            HashSet<StoredPersistentId> replacements, List<LoadPiChange> changes, out StoredPersistentId savedId)
        {
            savedId = default;
            if (entry.EntityIndex < 0) return;
            var saved = prepared.SavedEntities[entry.EntityIndex];
            if (prepared.Mapping.KeepRuntimeIdentity.IsCreated &&
                prepared.Mapping.KeepRuntimeIdentity[entry.EntityIndex] != 0) return;
            savedId = saved.Id;
            var mapping = prepared.Mapping.State[entry.EntityIndex];
            if (!savedId.IsValid || (mapping != MappingState.Mapped && mapping != MappingState.None)) return;
            if (saved.Exists == 0)
                changes.Add(new LoadPiChange(savedId, LoadPiAction.MarkDestroyed, index));
            else if (replacements?.Contains(savedId) != true)
                changes.Add(new LoadPiChange(savedId, LoadPiAction.Bind, index));
        }
    }
}
