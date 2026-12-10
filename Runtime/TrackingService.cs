using System;
using ECSave.Application.Execution;
using Unity.Entities;

namespace ECSave
{
    public sealed class TrackingService
    {
        private readonly SaveSystemLifetime _lifetime;

        internal TrackingService(SaveSystemLifetime lifetime) => _lifetime = lifetime;

        internal Func<StoredPersistentId, Entity> MappingProvider { get; private set; }
        internal bool CollectPostLoadMappings { get; private set; }

        public bool TryGetEntity(PersistentId persistentId, out Entity entity)
        {
            _lifetime.RequireSnapshotWorld();
            return _lifetime.Tracking.TryGetEntity(persistentId.StoredValue, out entity);
        }

        public bool TryGetPersistentId(Entity entity, out PersistentId persistentId)
        {
            _lifetime.RequireSnapshotWorld();
            var found = _lifetime.Tracking.TryGetPersistentId(entity, out var storedId);
            persistentId = new PersistentId(storedId);
            return found;
        }

        public bool RegisterIdentity(PersistentId persistentId, Entity entity)
        {
            _lifetime.RequireTrackingMutation();
            if (persistentId.Kind != PersistentIdKind.Explicit)
                throw new ArgumentException("An explicit PersistentId is required.", nameof(persistentId));
            return _lifetime.Tracking.Track(entity, persistentId.StoredValue);
        }

        public void Track(Entity entity)
        {
            _lifetime.RequireTrackingMutation();
            if (!_lifetime.Tracking.Track(entity))
                throw new InvalidOperationException("The entity could not be tracked.");
        }

        public void Track(Entity entity, PersistentId explicitPersistentId)
        {
            if (!RegisterIdentity(explicitPersistentId, entity))
                throw new InvalidOperationException("The explicit PersistentId conflicts with a live binding.");
        }

        public void Untrack(Entity entity)
        {
            _lifetime.RequireTrackingMutation();
            _lifetime.Tracking.Untrack(entity);
        }

        public void SetMappingProvider(Func<PersistentId, Entity> provider)
        {
            _lifetime.RequireTrackingMutation();
            MappingProvider = provider == null ? null : id => provider(new PersistentId(id));
        }

        public void EnablePostLoadMappingsCollection(bool enable)
        {
            _lifetime.RequireTrackingMutation();
            CollectPostLoadMappings = enable;
        }
    }
}
