using System.Collections.Generic;
using ECSave.Application.Apply;
using ECSave.Application.Tracking;
using ECSave.Dod.Store;
using ECSave.EcsGateway.Managed;
using Unity.Entities;

namespace ECSave.Application.Load
{
    internal static class ProviderPiReplacements
    {
        // savedIds includes all PI entries, including Exists=false and entries outside the restoration region.
        internal static bool TryResolve(EntityManager manager, PiStateManager state, Entity target,
            StoredPersistentId incoming, bool incomingExists, bool fromProvider, ISet<StoredPersistentId> savedIds,
            out ProviderPiReplacement replacement, LoadTrackingProjection tracking = null)
        {
            replacement = default;
            if (!incoming.IsValid || !savedIds.Contains(incoming) || !EcsStructural.EntityExists(manager, target)) return false;
            if (state.TryGet(incoming, out var current) && current.Exists && current.Entity != target &&
                tracking?.MatchesObservedDestruction(in current) != true) return false;
            if (!EcsStructural.TryGetLiveTrackingMarker(manager, target, out var marker)) return true;
            if (!state.TryGetTracked(target, marker.Slot, marker.Generation, out var previous)) return false;
            if (incoming == previous.Id) return true;
            if (!fromProvider || previous.Id.Kind != StoredPersistentIdKind.AutoAssigned || savedIds.Contains(previous.Id)) return false;
            // A saved tombstone goes through the ordinary deletion plan and never becomes a live binding.
            if (incomingExists) replacement = new ProviderPiReplacement(incoming, previous);
            return true;
        }
    }
}
