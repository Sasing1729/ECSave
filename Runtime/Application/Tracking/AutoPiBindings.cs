using System.Collections;
using System.Collections.Generic;
using System.Threading;
using ECSave.Application.Execution;
using ECSave.Dod.Jobs;
using ECSave.Dod.Store;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using Unity.Jobs;

namespace ECSave.Application.Tracking
{
    internal sealed class AutoPiBindings : IWorkerSafeDisposable
    {
        private const int MaximumRetainedIndexCapacity = 131_072;
        private static Dictionary<StoredPersistentId, PiStateRecord> _pooledIndex;

        private PiSlotSnapshot _snapshot;
        private readonly BufferScope _slots;
        private Dictionary<StoredPersistentId, PiStateRecord> _ownedIndex;
        private IReadOnlyDictionary<StoredPersistentId, PiStateRecord> _bindings;
        internal bool IsDisposed { get; private set; }
        internal PiSlotSnapshot Slots => _slots.IsDisposed ? default : _snapshot;

        internal AutoPiBindings(PiStateManager state, BufferScope buffers)
        {
            _slots = buffers.Own(new BufferScope());
            buffers.Own(this);
            _snapshot = state.CaptureLoadStart(_slots, out var pending);
            pending.Complete();
        }

        internal AutoPiBindings(PiStateManager state, BufferScope buffers, out Unity.Jobs.JobHandle pending)
        {
            _slots = buffers.Own(new BufferScope());
            buffers.Own(this);
            _snapshot = state.CaptureLoadStart(_slots, out pending);
        }

        internal void IndexRecords(bool retainForApply = false)
        {
            if (IsDisposed || (_bindings == null && _slots.IsDisposed))
                throw new System.ObjectDisposedException(nameof(AutoPiBindings));
            if (_bindings == null)
            {
                if (retainForApply && _snapshot.Length >= PiStateManager.ParallelCopyThreshold && _snapshot.AllLiveAuto())
                    _bindings = new DeferredAutoPiIndex(_snapshot, _slots, this);
                else
                    _bindings = CreateIndex(_snapshot);
            }
            if (!retainForApply && !_slots.IsDisposed)
            {
                if (_bindings is DeferredAutoPiIndex deferred) _bindings = deferred.Records;
                ReleaseColumns();
            }
        }

        internal PiSlotSnapshot CaptureForApply(PiStateManager state, BufferScope storage)
        {
            if (_bindings == null || _slots.IsDisposed || !_snapshot.IsCreated) return state.CaptureSlots(storage);
            return state.MatchesSnapshot(_snapshot) ? _snapshot : state.CaptureSlots(storage);
        }

        internal bool IsOriginalSnapshot(in PiSlotSnapshot snapshot) =>
            !_slots.IsDisposed && _snapshot.SharesColumns(snapshot);

        private void ReleaseColumns()
        {
            _snapshot = default;
            _slots.Dispose();
        }

        internal bool TryGetOriginal(StoredPersistentId id, out PiStateRecord original)
        {
            if (_bindings == null) IndexRecords();
            return _bindings.TryGetValue(id, out original);
        }

        internal IReadOnlyDictionary<StoredPersistentId, PiStateRecord> CompleteIndex(int count)
        {
            if (_bindings == null) IndexRecords();
            return _bindings.Count == count ? _bindings : null;
        }

        internal bool Matches(in PiStateRecord current)
        {
            return TryGetOriginal(current.Id, out var original) && new OriginalBinding(original).Matches(current);
        }

        internal Dictionary<StoredPersistentId, PiStateRecord> CreateIndex(PiSlotSnapshot snapshot)
        {
            var index = Interlocked.Exchange(ref _pooledIndex, null) ?? new Dictionary<StoredPersistentId, PiStateRecord>();
            try
            {
                snapshot.BuildIndex(liveAutoOnly: true, bindings: index);
                _ownedIndex = index;
                return index;
            }
            catch
            {
                ReturnIndex(index);
                throw;
            }
        }

        public void Dispose()
        {
            IsDisposed = true;
            _bindings = null;
            var index = Interlocked.Exchange(ref _ownedIndex, null);
            if (index != null) ReturnIndex(index);
        }

        private static void ReturnIndex(Dictionary<StoredPersistentId, PiStateRecord> index)
        {
            if (index.Capacity > MaximumRetainedIndexCapacity) return;
            index.Clear();
            Interlocked.CompareExchange(ref _pooledIndex, index, null);
        }
    }

    internal sealed class DeferredAutoPiIndex : IReadOnlyDictionary<StoredPersistentId, PiStateRecord>
    {
        private readonly PiSlotSnapshot _snapshot;
        private readonly BufferScope _lease;
        private readonly AutoPiBindings _owner;
        private Dictionary<StoredPersistentId, PiStateRecord> _records;

        internal DeferredAutoPiIndex(PiSlotSnapshot snapshot, BufferScope lease, AutoPiBindings owner)
        {
            _snapshot = snapshot;
            _lease = lease;
            _owner = owner;
        }

        internal Dictionary<StoredPersistentId, PiStateRecord> Records
        {
            get
            {
                EnsureAlive();
                if (_records != null) return _records;
                if (_lease.IsDisposed) throw new System.ObjectDisposedException(nameof(DeferredAutoPiIndex));
                return _records = _owner.CreateIndex(_snapshot);
            }
        }

        public int Count
        {
            get
            {
                EnsureAlive();
                return _snapshot.Length;
            }
        }

        private void EnsureAlive()
        {
            if (_owner.IsDisposed) throw new System.ObjectDisposedException(nameof(DeferredAutoPiIndex));
        }
        public PiStateRecord this[StoredPersistentId key] => Records[key];
        public bool TryGetValue(StoredPersistentId key, out PiStateRecord value) => Records.TryGetValue(key, out value);
        public bool ContainsKey(StoredPersistentId key) => Records.ContainsKey(key);
        public IEnumerable<StoredPersistentId> Keys => Records.Keys;
        public IEnumerable<PiStateRecord> Values => Records.Values;
        public IEnumerator<KeyValuePair<StoredPersistentId, PiStateRecord>> GetEnumerator() => Records.GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    [BurstCompile]
    internal readonly struct PiSlotSnapshot
    {
        private readonly NativeArray<StoredPersistentId>.ReadOnly _ids;
        private readonly NativeArray<Entity>.ReadOnly _entities;
        private readonly NativeArray<uint>.ReadOnly _generations;
        private readonly NativeArray<byte>.ReadOnly _flags;
        private readonly int _count;
        private readonly long _storeId;
        private readonly ulong _storeVersion;

        internal PiSlotSnapshot(NativeArray<StoredPersistentId>.ReadOnly ids, NativeArray<Entity>.ReadOnly entities,
            NativeArray<uint>.ReadOnly generations, NativeArray<byte>.ReadOnly flags, int count,
            long storeId = 0, ulong storeVersion = 0)
        {
            _ids = ids;
            _entities = entities;
            _generations = generations;
            _flags = flags;
            _count = count;
            _storeId = storeId;
            _storeVersion = storeVersion;
        }

        internal bool MatchesStoreVersion(long storeId, ulong version) =>
            IsCreated && _storeId != 0 && _storeId == storeId && _storeVersion == version;

        internal bool IsCreated => _ids.IsCreated;
        internal int Length => _ids.Length;

        internal unsafe bool AllLiveAuto() =>
            _count == Length && _flags.Length == Length && _generations.Length == Length && _entities.Length == Length &&
            AreLiveAutoSlots((StoredPersistentId*)_ids.GetUnsafeReadOnlyPtr(), (byte*)_flags.GetUnsafeReadOnlyPtr(), Length);

        [BurstCompile]
        internal static unsafe bool AreLiveAutoSlots(StoredPersistentId* ids, byte* flags, int count)
        {
            for (int i = 0; i < count; i++)
                if (ids[i].Kind != StoredPersistentIdKind.AutoAssigned || (flags[i] & PiFlags.Exists) == 0) return false;
            return true;
        }

        internal void SetIndexSource(ref IndexDenseBindingsJob job)
        {
            job.Ids = _ids;
            job.Entities = _entities;
            job.Generations = _generations;
            job.Flags = _flags;
        }

        internal bool SharesColumns(in PiSlotSnapshot other) =>
            IsCreated && other.IsCreated && _count == other._count &&
            SameStorage(_ids, other._ids) && SameStorage(_entities, other._entities) &&
            SameStorage(_generations, other._generations) && SameStorage(_flags, other._flags);

        private static unsafe bool SameStorage<T>(NativeArray<T>.ReadOnly left, NativeArray<T>.ReadOnly right) where T : unmanaged =>
            left.Length == right.Length && left.GetUnsafeReadOnlyPtr() == right.GetUnsafeReadOnlyPtr();

        internal bool MatchesColumns(in PiStateSlots current, int count)
        {
            int length = _ids.Length;
            if (_count != count || length != current.Keys.Length || length != current.Entities.Length ||
                length != current.Generations.Length || length != current.Flags.Length ||
                length != _entities.Length || length != _generations.Length || length != _flags.Length) return false;
            if (length < 16_384)
                return ComparePiSlotColumnsJob.Equal(_ids, current.Keys, 0, length) &&
                    ComparePiSlotColumnsJob.Equal(_entities, current.Entities, 0, length) &&
                    ComparePiSlotColumnsJob.Equal(_generations, current.Generations, 0, length) &&
                    ComparePiSlotColumnsJob.Equal(_flags, current.Flags, 0, length);

            int batches = 1 + (length - 1) / ComparePiSlotColumnsJob.RowsPerBatch;
            using var matches = new NativeArray<byte>(batches, Allocator.TempJob, NativeArrayOptions.UninitializedMemory);
            var compare = new ComparePiSlotColumnsJob
            {
                Current = current, Ids = _ids, Entities = _entities, Generations = _generations,
                Flags = _flags, Matches = matches
            };
            compare.Schedule(batches, 1).Complete();
            for (int i = 0; i < batches; i++)
                if (matches[i] == 0) return false;
            return true;
        }

        internal bool Matches(in PiStateRecord original)
        {
            int slot = original.Slot;
            return (uint)slot < (uint)_ids.Length && _ids[slot] == original.Id &&
                _entities[slot] == original.Entity && _generations[slot] == original.Generation && _flags[slot] == original.Flags;
        }

        internal Dictionary<StoredPersistentId, PiStateRecord> BuildIndex(bool liveAutoOnly) => BuildIndex(liveAutoOnly, null);

        internal Dictionary<StoredPersistentId, PiStateRecord> BuildIndex(bool liveAutoOnly,
            Dictionary<StoredPersistentId, PiStateRecord> bindings)
        {
            int capacity = _count;
            if (liveAutoOnly)
            {
                capacity = 0;
                for (int slot = 0; slot < _ids.Length; slot++)
                    if (IsLiveAuto(slot)) capacity++;
            }
            if (bindings == null) bindings = new Dictionary<StoredPersistentId, PiStateRecord>(capacity);
            else
            {
                bindings.Clear();
                bindings.EnsureCapacity(capacity);
            }
            if (capacity == 0) return bindings;
            for (int slot = 0; slot < _ids.Length; slot++)
            {
                var id = _ids[slot];
                byte flags = _flags[slot];
                if (!id.IsValid || (liveAutoOnly && !IsLiveAuto(slot))) continue;
                bindings.Add(id, new PiStateRecord(id, _entities[slot], slot, _generations[slot], flags));
            }
            return bindings;
        }

        private bool IsLiveAuto(int slot) =>
            _ids[slot].Kind == StoredPersistentIdKind.AutoAssigned && (_flags[slot] & PiFlags.Exists) != 0;
    }
}
