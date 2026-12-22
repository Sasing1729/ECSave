using System;
using System.Threading;
using ECSave.Application.Execution;
using ECSave.Codec;
using ECSave.Dod.Jobs;
using ECSave.Dod.Store;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Profiling;

namespace ECSave.Application.Tracking
{
    /// <summary>Owns the PI store and is its sole main-thread writer.</summary>
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
    internal sealed class PiStateManager : IDisposable
    {
        private static long _nextStoreId;
        private readonly long _storeId = Interlocked.Increment(ref _nextStoreId);
        private ulong _mutationVersion = 1;
        private PiStore _store;
        private readonly LoadRegionStorage _loadRegion = new LoadRegionStorage();
        internal NativeArray<Entity> AcquireLoadRegion(BufferScope operation, int length) => _loadRegion.Acquire(operation, length);

        private readonly LoadStartColumns _loadStartColumns = new LoadStartColumns();
        private PiAllocator<Xxh3PiHasher> _allocator;
        internal PiAllocator<Xxh3PiHasher> AllocatorState { get => _allocator; set => _allocator = value; }

        internal PiStateManager(PiAllocator<Xxh3PiHasher> allocator, int initialCapacity = 16)
        {
            _allocator = allocator;
            _store = PiStore.Create(initialCapacity, Allocator.Persistent);
        }

        internal int Count
        {
            get { RequireStore(); return _store.Count; }
        }

        internal bool TryReserveForLoad(int insertions, int releases)
        {
            RequireStore();
            return _store.TryReserve(insertions, releases);
        }

        internal PiSlotSnapshot CaptureSlots(BufferScope buffers)
        {
            var snapshot = CaptureSlots(buffers, out var pending);
            pending.Complete();
            return snapshot;
        }

        internal static readonly ProfilerMarker SlotAllocationWork = new ProfilerMarker("ECSave.Load.L0.AllocateColumns");
        internal static readonly ProfilerMarker SlotScheduleWork = new ProfilerMarker("ECSave.Load.L0.ScheduleCopy");
        internal static readonly ProfilerMarker SlotReuseWork = new ProfilerMarker("ECSave.Load.L0.ReuseColumns");
        internal const int ParallelCopyThreshold = 16_384;

        internal PiSlotSnapshot CaptureSlots(BufferScope buffers, out JobHandle pending)
        {
            RequireStore();
            return CopySlots(LoadStartColumns.Allocate(buffers, _store.SlotCount), out pending);
        }

        internal PiSlotSnapshot CaptureLoadStart(BufferScope buffers, out JobHandle pending)
        {
            RequireStore();
            var copy = _loadStartColumns.Acquire(buffers, _store.SlotCount);
            using (SlotScheduleWork.Auto()) return CopySlots(copy, out pending);
        }

        private PiSlotSnapshot CopySlots(CopyPiSlotColumnsJob copy, out JobHandle pending)
        {
            copy.Slots = ReadSlots();
            int length = copy.Keys.Length;
            var snapshot = new PiSlotSnapshot(copy.Keys.AsReadOnly(), copy.Entities.AsReadOnly(),
                copy.Generations.AsReadOnly(), copy.Flags.AsReadOnly(), _store.Count, _storeId, _mutationVersion);
            pending = default;
            if (length >= ParallelCopyThreshold) pending = copy.ScheduleBatch(length, 2048);
            else copy.Execute(0, length);
            return snapshot;
        }

        internal bool MatchesSnapshot(in PiSlotSnapshot snapshot)
        {
            RequireStore();
            if (snapshot.MatchesStoreVersion(_storeId, _mutationVersion)) return true;
            return snapshot.MatchesColumns(ReadSlots(), _store.Count);
        }

        private PiStateSlots ReadSlots() => new PiStateSlots
        {
            Keys = _store.Key,
            Entities = _store.Entity,
            Generations = _store.Generation,
            Flags = _store.Flags
        };

        internal bool TryRegisterAuto(EntityManager manager, Entity entity, in CompiledRegistryView registry,
            out PiStateRecord state) => TryRegisterAuto(entity, TrackingCollectionPolicy.ShouldCollect(manager, entity, in registry), out state);

        internal bool TryRegisterAuto(Entity entity, bool collectOnDestroy, out PiStateRecord state)
        {
            RequireStore();
            RequireEntity(entity);
            var allocator = _allocator;
            var id = allocator.Next(in _store);
            if (!TryRegister(in id, entity, collectOnDestroy, out state)) return false;
            _allocator = allocator;
            return true;
        }

        internal bool TryRegister(in StoredPersistentId id, Entity entity, bool collectOnDestroy, out PiStateRecord state)
        {
            RequireStore();
            RequireEntity(entity);
            state = default;
            if (!id.IsValid) return false;
            byte flags = PiFlags.Exists | PiFlags.Tracked;
            if (id.Kind == StoredPersistentIdKind.Explicit) flags |= PiFlags.Explicit;
            if (id.Kind == StoredPersistentIdKind.AutoAssigned && collectOnDestroy) flags |= PiFlags.CollectOnDestroy;

            if (_store.TryGetSlot(in id, out int slot))
            {
                var original = ReadSlot(slot);
                if (original.Exists)
                {
                    if (original.Entity != entity) return false;
                    state = original;
                    return true;
                }

                if ((original.Flags & PiFlags.CollectOnDestroy) == 0)
                    flags = (byte)(flags & ~PiFlags.CollectOnDestroy);
                if (!_store.TryRebindDestroyed(slot, entity, flags)) return false;
            }
            else if (!_store.TryAdd(in id, entity, flags, out slot)) return false;
            _mutationVersion++;
            state = ReadSlot(slot);
            return true;
        }

        internal bool TryGet(in StoredPersistentId id, out PiStateRecord state)
        {
            RequireStore();
            if (_store.TryGetSlot(in id, out int slot))
            {
                state = ReadSlot(slot);
                return true;
            }
            state = default;
            return false;
        }

        internal bool IsTracked(Entity entity, int slot, uint generation)
        {
            RequireStore();
            return entity != Entity.Null && _store.IsLive(slot, generation) && _store.Entity[slot] == entity &&
                (_store.Flags[slot] & PiFlags.Exists) != 0;
        }

        internal bool TryGetTracked(Entity entity, int slot, uint generation, out PiStateRecord state)
        {
            state = IsTracked(entity, slot, generation) ? ReadSlot(slot) : default;
            return state.Id.IsValid;
        }

        internal bool RestoreAfterLoad(in StoredPersistentId id, in PiStateRecord original)
        {
            RequireStore();
            if (!_store.TryGetSlot(in id, out int slot))
            {
                if (original.Id != id || !_store.RestoreReleased(in original)) return false;
                _mutationVersion++;
                return true;
            }
            if (!original.Id.IsValid)
            {
                uint generation = _store.Generation[slot];
                if (!_store.Remove(slot)) return false;
                _store.Generation[slot] = generation;
                _mutationVersion++;
                return true;
            }
            if (slot != original.Slot || original.Id != id) return false;
            _store.Entity[slot] = original.Entity;
            _store.Flags[slot] = original.Flags;
            _store.Generation[slot] = original.Generation;
            _mutationVersion++;
            return true;
        }

        internal bool TryMarkDestroyed(Entity entity, int slot, uint generation) =>
            TryMarkDestroyed(entity, slot, generation, out _);

        internal bool TryMarkDestroyed(Entity entity, int slot, uint generation, out PiStateRecord destroyed)
        {
            destroyed = default;
            if (!IsTracked(entity, slot, generation)) return false;
            _store.Flags[slot] = (byte)((_store.Flags[slot] & ~(PiFlags.Exists | PiFlags.Tracked)) | PiFlags.Destroyed);
            destroyed = ReadSlot(slot);
            _mutationVersion++;
            return true;
        }

        internal bool TrySetDestroyedForLoad(in StoredPersistentId id)
        {
            RequireStore();
            if (!_store.TryGetSlot(in id, out int slot))
            {
                byte flags = id.Kind == StoredPersistentIdKind.Explicit ? PiFlags.Explicit : (byte)0;
                if (!_store.TryAdd(in id, Entity.Null, (byte)(flags | PiFlags.Destroyed), out _)) return false;
                _mutationVersion++;
                return true;
            }
            _store.Flags[slot] = (byte)((_store.Flags[slot] & ~(PiFlags.Exists | PiFlags.Tracked | PiFlags.CollectOnDestroy)) | PiFlags.Destroyed);
            _mutationVersion++;
            return true;
        }

        internal bool TryRetain(Entity entity, int slot, uint generation)
        {
            if (!IsTracked(entity, slot, generation)) return false;
            _store.Flags[slot] = (byte)(_store.Flags[slot] & ~PiFlags.CollectOnDestroy);
            _mutationVersion++;
            return true;
        }

        internal bool TryRelease(in PiStateRecord state)
        {
            RequireStore();
            if (!Matches(in state) || !_store.Remove(state.Slot)) return false;
            _mutationVersion++;
            return true;
        }

        internal void CopyStates(NativeArray<PiStateRecord> destination) => CreateStateCopy(destination).Execute();

        internal JobHandle ScheduleStateCopy(NativeArray<PiStateRecord> destination) => CreateStateCopy(destination).Schedule();

        internal bool TryScheduleDenseResolvedStateCopy(NativeArray<PiStateRecord> destination,
            NativeArray<PiSlotObservation> observations, ErrorWriter errors, JobHandle dependency, out JobHandle scheduled)
        {
            var copy = CreateStateCopy(destination);
            if (destination.Length != copy.Slots.Keys.Length || observations.Length != destination.Length)
            {
                scheduled = default;
                return false;
            }

            scheduled = new CopyResolvedDensePiStatesJob
            {
                Slots = copy.Slots, States = destination, Observations = observations, Errors = errors,
            }.Schedule(destination.Length, 256, dependency);
            return true;
        }

        internal MappingSlotLookup ReadMappingSlots()
        {
            RequireStore();
            return new MappingSlotLookup(in _store);
        }

        internal TrackingSlotLookup ReadTrackingSlots()
        {
            RequireStore();
            return new TrackingSlotLookup(_store.Entity, _store.Generation);
        }

        private CopyPiStatesJob CreateStateCopy(NativeArray<PiStateRecord> destination)
        {
            RequireStore();
            if (!destination.IsCreated || destination.Length != _store.Count)
                throw new ArgumentException("The PI snapshot must have one entry per registered PI.", nameof(destination));
            return new CopyPiStatesJob
            {
                Slots = ReadSlots(),
                Destination = destination,
            };
        }

        internal NativeArray<PersistentIdSnapshotEntry> CopyPersistentIdStates(Allocator allocator)
        {
            RequireStore();
            var entries = new NativeArray<PersistentIdSnapshotEntry>(_store.Count, allocator, NativeArrayOptions.UninitializedMemory);
            int written = 0;
            for (int slot = 0; slot < _store.SlotCount; slot++)
            {
                var id = _store.Key[slot];
                if (id.IsValid)
                    entries[written++] = new PersistentIdSnapshotEntry(id, (_store.Flags[slot] & PiFlags.Exists) != 0);
            }
            return entries;
        }

        public void Dispose()
        {
            _loadStartColumns.Dispose();
            _loadRegion.Dispose();
            _store.Dispose();
        }

        private bool Matches(in PiStateRecord state) => _store.IsLive(state.Slot, state.Generation) &&
            _store.Key[state.Slot] == state.Id && _store.Entity[state.Slot] == state.Entity;

        private PiStateRecord ReadSlot(int slot) => new PiStateRecord(_store.Key[slot], _store.Entity[slot], slot,
            _store.Generation[slot], _store.Flags[slot]);

        private void RequireStore()
        {
            if (!_store.IsCreated) throw new ObjectDisposedException(nameof(PiStateManager));
        }

        private static void RequireEntity(Entity entity)
        {
            if (entity == Entity.Null) throw new ArgumentException("A live PI requires an entity.", nameof(entity));
        }
    }
}
