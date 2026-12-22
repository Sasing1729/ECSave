using System;
using System.Collections.Generic;
using ECSave.Dod.Jobs;
using ECSave.Dod.Store;
using ECSave.EcsGateway.Managed;
using ECSave.EcsGateway.Unmanaged;
using Unity.Collections;
using Unity.Entities;

namespace ECSave.Application.Tracking
{
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
    internal sealed class TrackingCoordinator : ITickHandler, IDisposable
    {
        private readonly World _world;
        private readonly PiStateManager _state;
        private readonly CompiledRegistryView _registry;
        private readonly IDerivedIdentityLookup _derived;
        private readonly EntityQuery _destroyedTargets;
        private readonly EntityQuery _newTargets;
        private readonly EntityQuery _trackedMappingTargets;
        private readonly bool _hasTrackableTypes;
        private readonly HashSet<Entity> _excludedEntities = new HashSet<Entity>();
        private EcsTrackingSystem _system;
        private bool _disposed;
        private sealed class RestorationRequirements
        {
            internal bool FullRestore;
        }

        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<World, RestorationRequirements>
            Requirements = new System.Runtime.CompilerServices.ConditionalWeakTable<World, RestorationRequirements>();
        private readonly RestorationRequirements _requirements;
        private List<PiStateRecord> _pendingOmissions;
        internal bool OperationActive { get; set; }
        internal bool RequiresFullRestore => _requirements.FullRestore;
        internal void RequireFullRestore() => _requirements.FullRestore = true;

        internal World World => _world;
        internal PiStateManager PiState => _state;
        internal EntityQuery? TrackedMappingTargets => _disposed ? null : _trackedMappingTargets;

        internal TrackingCoordinator(World world, PiStateManager state, in CompiledRegistryView registry,
            IDerivedIdentityLookup derived = null)
        {
            _world = world ?? throw new ArgumentNullException(nameof(world));
            _state = state ?? throw new ArgumentNullException(nameof(state));
            _requirements = Requirements.GetValue(world, _ => new RestorationRequirements());
            _registry = registry;
            _derived = derived;
            using var typeStorage = new NativeList<ComponentType>(Allocator.Temp);
            var trackableTypes = typeStorage;
            foreach (var type in registry.Types)
            {
                if ((type.Flags & TypeFlags.TrackExcluded) != 0) continue;
                var component = type.Kind == TypeKind.ChunkComponent ? EcsTypes.GetChunkComponentQueryType(type.TypeIndex) :
                    EcsTypes.ReadOnlyComponent(type.TypeIndex);
                if (!trackableTypes.Contains(component)) trackableTypes.Add(component);
            }

            var manager = EcsWorld.GetEntityManager(world);
            _destroyedTargets = EcsQueries.CreateDestroyedTrackingTargets(manager);
            try { _trackedMappingTargets = EcsQueries.CreateTrackedLoadMappingTargets(manager); }
            catch
            {
                EcsQueries.Dispose(_destroyedTargets);
                throw;
            }
            _hasTrackableTypes = trackableTypes.Length != 0;
            if (!_hasTrackableTypes) return;
            try { _newTargets = EcsQueries.CreateNewTrackingTargets(manager, ref trackableTypes); }
            catch
            {
                EcsQueries.Dispose(_trackedMappingTargets);
                EcsQueries.Dispose(_destroyedTargets);
                throw;
            }
        }

        public void Tick() => Synchronize(!OperationActive);

        internal void SynchronizeForSerialization() => Synchronize(true);

        private void Synchronize(bool canRelease)
        {
            var manager = GetManager();
            _excludedEntities.RemoveWhere(entity => !EcsStructural.EntityExists(manager, entity));
            using var destroyed = TrackingObservationReader.ReadTargets(manager, _destroyedTargets, readMarkers: true);
            using var pending = ReadNewTargets(manager);
            if (canRelease) ReleaseOmittedDeletions();
            ApplyDestructions(manager, destroyed.AsArray(), canRelease);
            EnrollNewTargets(manager, pending.AsArray());
        }

        internal void AttachToSimulation()
        {
            GetManager();
            if (_system == null) _system = EcsTrackingSystem.AttachToSimulation(_world, this);
        }

        internal bool TryGetEntity(StoredPersistentId id, out Entity entity)
        {
            var manager = GetManager();
            if (_state.TryGet(id, out var state) && TryGetBinding(manager, state.Entity, out var live) && live.Id == id)
            {
                entity = state.Entity;
                return true;
            }
            entity = Entity.Null;
            return false;
        }

        internal bool TryGetPersistentId(Entity entity, out StoredPersistentId id)
        {
            bool found = TryGetBinding(GetManager(), entity, out var binding);
            id = binding.Id;
            return found;
        }

        internal void ReleaseUnloadedDerived(Entity entity, StoredPersistentId id)
        {
            var manager = GetManager();
            if (!_state.TryGet(id, out var binding) || !binding.Exists || binding.Entity != entity)
                return;

            if (EcsStructural.EntityExists(manager, entity) &&
                EcsStructural.TryGetTrackingMarker(manager, entity, out var marker) &&
                marker.Slot == binding.Slot && marker.Generation == binding.Generation)
            {
                using var unloaded = new NativeArray<Entity>(new[] { entity }, Allocator.Temp);
                EcsStructural.RemoveTrackingEnrollment(manager, unloaded);
            }

            if (!_state.TryRelease(in binding))
                throw new InvalidOperationException("The unloaded Base Source PI could not be released.");
        }

        internal void RegisterDerivedBatch(IReadOnlyList<(Entity Entity, StoredPersistentId Id)> requests)
        {
            var manager = GetManager();
            var section = EcsStructural.BeginApplySection(manager);
            var previous = new (PiStateRecord Incoming, PiStateRecord Automatic, bool Alive,
                bool Tracked, ECSaveTracked Marker, bool Excluded)[requests.Count];
            var entities = new HashSet<Entity>();
            var ids = new HashSet<StoredPersistentId>();
            int insertions = 0, releases = 0;
            for (int index = 0; index < requests.Count; index++)
            {
                var (entity, id) = requests[index];
                RequireLiveEntity(manager, entity);
                RequireDerived(id);
                if (!entities.Add(entity) || !ids.Add(id))
                    throw new InvalidOperationException("A Base Source binding occurs more than once.");
                if (!_state.TryGet(id, out var incoming)) insertions++;
                if (incoming.Exists)
                    throw new InvalidOperationException("The derived PI already has a live binding.");
                if (TryGetBinding(manager, entity, out var automatic))
                {
                    if (automatic.Id.Kind != StoredPersistentIdKind.AutoAssigned)
                        throw new InvalidOperationException("An explicit or derived PI cannot be replaced.");
                    releases++;
                }
                previous[index] = (incoming, automatic, EcsStructural.HasAliveMarker(manager, entity),
                    EcsStructural.TryGetTrackingMarker(manager, entity, out var marker), marker, _excludedEntities.Contains(entity));
            }
            if (!_state.TryReserveForLoad(insertions, releases))
                throw new InvalidOperationException("The derived PI bindings could not be reserved.");

            int completed = 0;
            try
            {
                for (; completed < requests.Count; completed++)
                    if (!Track(requests[completed].Entity, requests[completed].Id))
                        throw new InvalidOperationException("The derived PI could not be registered.");
            }
            catch
            {
                for (int index = completed - 1; index >= 0; index--)
                {
                    var (entity, id) = requests[index];
                    var undo = previous[index];
                    if (!_state.RestoreAfterLoad(id, undo.Incoming) ||
                        (undo.Automatic.Id.IsValid && !_state.RestoreAfterLoad(undo.Automatic.Id, undo.Automatic)))
                        throw new InvalidOperationException("The original PI bindings could not be restored.");
                    EcsStructural.RestoreTrackingMarkers(manager, section, entity, undo.Alive, undo.Tracked, undo.Marker);
                    if (undo.Excluded) _excludedEntities.Add(entity);
                }
                throw;
            }
        }

        internal bool Track(Entity entity, StoredPersistentId requested = default)
        {
            var manager = GetManager();
            RequireLiveEntity(manager, entity);
            var section = EcsStructural.BeginApplySection(manager);
            bool hasBinding = TryGetBinding(manager, entity, out var existing);
            if (hasBinding && (!requested.IsValid || existing.Id == requested))
            {
                _state.TryRetain(entity, existing.Slot, existing.Generation);
                _excludedEntities.Remove(entity);
                return true;
            }
            if (hasBinding && existing.Id.Kind != StoredPersistentIdKind.AutoAssigned) return false;

            var allocator = _state.AllocatorState;
            PiStateRecord previous = default;
            PiStateRecord registered;
            if (requested.IsValid)
            {
                _state.TryGet(requested, out previous);
                if (previous.Exists && TryGetBinding(manager, previous.Entity, out var bound) && bound.Id == requested)
                    return false;
                if (previous.Exists) _state.TryMarkDestroyed(previous.Entity, previous.Slot, previous.Generation);
                if (!_state.TryRegister(requested, entity, false, out registered))
                {
                    if (previous.Exists) _state.RestoreAfterLoad(requested, previous);
                    return false;
                }
            }
            else if (!_state.TryRegisterAuto(entity, false, out registered)) return false;

            bool hadAlive = EcsStructural.HasAliveMarker(manager, entity);
            bool hadTracked = EcsStructural.TryGetTrackingMarker(manager, entity, out var marker);
            try
            {
                EcsStructural.EnsureTrackingMarkers(manager, section, entity, registered.Slot, registered.Generation);
                if (hasBinding && !_state.TryRelease(existing))
                    throw new InvalidOperationException("The old automatic PI could not be released.");
            }
            catch
            {
                _state.RestoreAfterLoad(registered.Id, previous);
                _state.AllocatorState = allocator;
                EcsStructural.RestoreTrackingMarkers(manager, section, entity, hadAlive, hadTracked, marker);
                throw;
            }
            _excludedEntities.Remove(entity);
            return true;
        }

        internal void Untrack(Entity entity)
        {
            var manager = GetManager();
            RequireLiveEntity(manager, entity);
            if (!_excludedEntities.Add(entity)) return;
            try
            {
                if (!TryGetBinding(manager, entity, out var existing)) return;
                var section = EcsStructural.BeginApplySection(manager);
                using var entities = new NativeArray<Entity>(new[] { entity }, Allocator.Temp);
                EcsStructural.RemoveTrackingEnrollment(manager, entities);
                if (!_state.TryRelease(existing))
                {
                    EcsStructural.EnsureTrackingMarkers(manager, section, entity, existing.Slot, existing.Generation);
                    throw new InvalidOperationException("The entity's PI could not be released.");
                }
            }
            catch
            {
                _excludedEntities.Remove(entity);
                throw;
            }
        }

        private bool TryGetBinding(EntityManager manager, Entity entity, out PiStateRecord binding)
        {
            binding = default;
            return EcsStructural.IsLiveLoadTarget(manager, entity) &&
                EcsStructural.TryGetLiveTrackingMarker(manager, entity, out var marker) &&
                _state.TryGetTracked(entity, marker.Slot, marker.Generation, out binding);
        }

        private static void RequireLiveEntity(EntityManager manager, Entity entity)
        {
            if (entity == Entity.Null || !EcsStructural.IsLiveLoadTarget(manager, entity))
                throw new ArgumentException("Expected a live Entity in the save system's World.", nameof(entity));
        }

        internal LoadTrackingProjection CaptureLoadProjection()
        {
            var manager = GetManager();
            using var destroyed = TrackingObservationReader.ReadTargets(manager, _destroyedTargets, readMarkers: true);
            using var observedDeaths = new NativeList<PiStateRecord>(destroyed.Length, Allocator.Temp);
            foreach (var row in destroyed.AsArray())
                if (_state.TryGetTracked(row.Entity, row.Marker.Slot, row.Marker.Generation, out var record))
                    observedDeaths.AddNoResize(record);

            if (_derived == null)
            {
                using var empty = new NativeArray<PendingTrackingEntity>(0, Allocator.Temp);
                return LoadTrackingProjection.Create(_state, empty.AsReadOnly(), observedDeaths.AsArray().AsReadOnly());
            }
            using var pending = ReadNewTargets(manager);
            using var derivedCandidates = new NativeList<PendingTrackingEntity>(pending.Length, Allocator.Temp);
            foreach (var row in pending.AsArray())
                if (!_excludedEntities.Contains(row.Entity) && _derived.TryGetDerived(row.Entity, out var id))
                    derivedCandidates.AddNoResize(new PendingTrackingEntity { Entity = row.Entity, DerivedId = RequireDerived(id) });

            return LoadTrackingProjection.Create(_state, derivedCandidates.AsArray().AsReadOnly(), observedDeaths.AsArray().AsReadOnly());
        }

        private NativeList<TrackingObservation> ReadNewTargets(EntityManager manager) => _hasTrackableTypes
            ? TrackingObservationReader.ReadTargets(manager, _newTargets, readMarkers: false)
            : new NativeList<TrackingObservation>(0, Allocator.TempJob);

        private void ApplyDestructions(EntityManager manager, NativeArray<TrackingObservation> destroyed, bool canRelease)
        {
            if (destroyed.Length == 0) return;
            using var storage = new NativeArray<Entity>(destroyed.Length, Allocator.Temp, NativeArrayOptions.UninitializedMemory);
            var entities = storage;
            for (int index = 0; index < destroyed.Length; index++)
            {
                var row = destroyed[index];
                if (_state.TryMarkDestroyed(row.Entity, row.Marker.Slot, row.Marker.Generation, out var destroyedState) &&
                    destroyedState.Id.Kind == StoredPersistentIdKind.AutoAssigned &&
                    (destroyedState.Flags & PiFlags.CollectOnDestroy) != 0)
                {
                    if (canRelease)
                    {
                        if (_state.TryRelease(destroyedState)) RequireFullRestore();
                    }
                    else (_pendingOmissions ??= new List<PiStateRecord>()).Add(destroyedState);
                }
                entities[index] = row.Entity;
            }
            EcsStructural.RemoveTrackingMarkers(manager, entities);
        }

        private void ReleaseOmittedDeletions()
        {
            if (_pendingOmissions == null) return;
            foreach (var candidate in _pendingOmissions)
            {
                if (!_state.TryGet(candidate.Id, out var current) || current.Slot != candidate.Slot ||
                    current.Generation != candidate.Generation || current.Entity != candidate.Entity || current.Exists ||
                    (current.Flags & (PiFlags.Destroyed | PiFlags.CollectOnDestroy)) != (PiFlags.Destroyed | PiFlags.CollectOnDestroy))
                    continue;
                if (_state.TryRelease(current)) RequireFullRestore();
            }
            _pendingOmissions = null;
        }

        private void EnrollNewTargets(EntityManager manager, NativeArray<TrackingObservation> pending)
        {
            if (pending.Length == 0) return;
            using var storage = new NativeList<Entity>(pending.Length, Allocator.Temp);
            foreach (var row in pending)
                if (!_excludedEntities.Contains(row.Entity)) storage.AddNoResize(row.Entity);
            var entities = storage.AsArray();
            if (entities.Length == 0) return;
            int completed = 0;
            try
            {
                EcsStructural.AddTrackingMarkers(manager, entities);
                for (; completed < entities.Length; completed++) Register(manager, entities[completed]);
            }
            catch
            {
                EcsStructural.RemoveTrackingEnrollment(manager, entities.GetSubArray(completed, entities.Length - completed));
                throw;
            }
        }

        private void Register(EntityManager manager, Entity entity)
        {
            PiStateRecord original = default;
            PiStateRecord binding;
            bool registered;
            if (_derived != null && _derived.TryGetDerived(entity, out var id))
            {
                RequireDerived(id);
                _state.TryGet(id, out original);
                registered = _state.TryRegister(id, entity, false, out binding);
            }
            else registered = _state.TryRegisterAuto(manager, entity, in _registry, out binding);

            if (!registered) throw new InvalidOperationException("The tracking PI could not be registered.");
            try
            {
                var marker = new ECSaveTracked { Slot = binding.Slot, Generation = binding.Generation };
                EcsStructural.WriteTrackingMarker(manager, entity, in marker);
            }
            catch
            {
                if (!_state.RestoreAfterLoad(in binding.Id, in original))
                    throw new InvalidOperationException("The tracking PI could not be restored after a marker update failed.");
                throw;
            }
        }

        private static StoredPersistentId RequireDerived(StoredPersistentId id) => id.Kind == StoredPersistentIdKind.Derived ? id :
            throw new InvalidOperationException("A Base Source tracking target requires a derived PI.");

        private EntityManager GetManager()
        {
            if (_disposed || !EcsWorld.IsCreated(_world)) throw new ObjectDisposedException(nameof(TrackingCoordinator));
            return EcsWorld.GetEntityManager(_world);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (!EcsWorld.IsCreated(_world)) return;
            try
            {
                if (_system != null)
                {
                    _system.Detach(this);
                    var manager = EcsWorld.GetEntityManager(_world);
                    EcsStructural.CompleteAllJobs(manager);
                    EcsStructural.ClearWorldTrackingMarkers(manager);
                }
            }
            finally
            {
                if (_hasTrackableTypes) EcsQueries.Dispose(_newTargets);
                EcsQueries.Dispose(_trackedMappingTargets);
                EcsQueries.Dispose(_destroyedTargets);
            }
        }
    }
}
