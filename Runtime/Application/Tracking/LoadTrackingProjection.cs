using System;
using System.Collections.Generic;
using ECSave.Dod.Store;
using Unity.Collections;
using Unity.Entities;

namespace ECSave.Application.Tracking
{
    internal struct PendingTrackingEntity
    {
        public Entity Entity;
        public StoredPersistentId DerivedId;
    }

    /// <summary>Read-only observations of derived identities and destroyed tracked entities.</summary>
    internal sealed class LoadTrackingProjection
    {
        private readonly Dictionary<StoredPersistentId, Entity> _derived;
        private readonly Dictionary<StoredPersistentId, PiStateRecord> _destroyed;
        internal bool HasObservedDestruction => _destroyed.Count != 0;

        private LoadTrackingProjection(Dictionary<StoredPersistentId, Entity> derived, Dictionary<StoredPersistentId, PiStateRecord> destroyed)
        {
            _derived = derived;
            _destroyed = destroyed;
        }

        internal static LoadTrackingProjection Create(PiStateManager state,
            NativeArray<PendingTrackingEntity>.ReadOnly pending, NativeArray<PiStateRecord>.ReadOnly destroyed)
        {
            var deaths = new Dictionary<StoredPersistentId, PiStateRecord>();
            foreach (var marker in destroyed)
                if (state.TryGetTracked(marker.Entity, marker.Slot, marker.Generation, out var current) && current.Id == marker.Id)
                    deaths[current.Id] = current;

            var derived = new Dictionary<StoredPersistentId, Entity>();
            var seen = new HashSet<Entity>();
            foreach (var candidate in pending)
            {
                var id = candidate.DerivedId;
                if (!id.IsValid) continue;
                if (candidate.Entity == Entity.Null || !seen.Add(candidate.Entity))
                    throw new ArgumentException("Derived identity candidates must be unique entities.", nameof(pending));
                if (id.Kind != StoredPersistentIdKind.Derived || (state.TryGet(id, out var existing) && existing.Exists &&
                    existing.Entity != candidate.Entity && !deaths.ContainsKey(id)))
                    throw new ArgumentException("The projected derived PI conflicts with an existing binding.", nameof(pending));
                if (!derived.TryAdd(id, candidate.Entity))
                    throw new ArgumentException("The projected derived PI appears more than once.", nameof(pending));
            }

            return new LoadTrackingProjection(derived, deaths);
        }

        internal bool TryGetDerived(StoredPersistentId id, out Entity entity) => _derived.TryGetValue(id, out entity);

        internal bool MatchesObservedDestruction(in PiStateRecord current) =>
            current.Exists && _destroyed.TryGetValue(current.Id, out var observed) && current.Entity == observed.Entity &&
            current.Slot == observed.Slot && current.Generation == observed.Generation;
    }
}
