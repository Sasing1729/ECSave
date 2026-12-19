using System;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;

namespace ECSave.Dod.Store
{
    internal static class PiFlags
    {
        public const byte Exists = 1;
        public const byte Destroyed = 2;
        public const byte Tracked = 4;
        public const byte Explicit = 8;
        public const byte CollectOnDestroy = 16;
    }

    internal readonly struct PiStateRecord
    {
        internal readonly StoredPersistentId Id;
        internal readonly Entity Entity;
        internal readonly int Slot;
        internal readonly uint Generation;
        internal readonly byte Flags;

        internal PiStateRecord(StoredPersistentId id, Entity entity, int slot, uint generation, byte flags)
        {
            Id = id;
            Entity = entity;
            Slot = slot;
            Generation = generation;
            Flags = flags;
        }

        internal bool Exists => (Flags & PiFlags.Exists) != 0;
    }

    internal readonly struct OriginalBinding
    {
        internal readonly int Slot;
        private readonly uint _generation;
        private readonly Entity _entity;

        internal OriginalBinding(in PiStateRecord original)
        {
            Slot = original.Slot;
            _generation = original.Generation;
            _entity = original.Entity;
        }

        internal bool Matches(in PiStateRecord current) =>
            Slot == current.Slot && _generation == current.Generation && _entity == current.Entity;
    }

    internal readonly struct MappingSlotLookup
    {
        private readonly UnsafeList<StoredPersistentId> _keys;
        private readonly UnsafeList<byte> _flags;
        private readonly TrackingSlotLookup _slots;
        private readonly UnsafeHashMap<StoredPersistentId, int> _index;

        internal MappingSlotLookup(in PiStore store)
        {
            _keys = store.Key;
            _flags = store.Flags;
            _slots = new TrackingSlotLookup(store.Entity, store.Generation);
            _index = store.IndexOf;
        }

        internal bool TryRead(Entity entity, int slot, uint generation, out PiStateRecord binding)
        {
            binding = default;
            if (!_slots.Matches(slot, generation, entity) || (_flags[slot] & PiFlags.Exists) == 0) return false;
            binding = new PiStateRecord(_keys[slot], entity, slot, generation, _flags[slot]);
            return binding.Id.IsValid;
        }

        internal bool HasLiveBinding(StoredPersistentId id) =>
            _index.TryGetValue(id, out int slot) && (_flags[slot] & PiFlags.Exists) != 0;

        internal bool IsIndexed(in PiStateRecord binding) =>
            _index.TryGetValue(binding.Id, out int slot) && slot == binding.Slot;
    }

    internal readonly struct TrackingSlotLookup
    {
        [ReadOnly] private readonly UnsafeList<Entity> _entities;
        [ReadOnly] private readonly UnsafeList<uint> _generations;

        internal TrackingSlotLookup(UnsafeList<Entity> entities, UnsafeList<uint> generations)
        {
            _entities = entities;
            _generations = generations;
        }

        internal int Length => _entities.Length;

        internal bool Matches(int slot, uint generation, Entity entity) =>
            (uint)slot < (uint)_entities.Length && _entities[slot] == entity && _generations[slot] == generation;
    }

    internal struct PiStore : IDisposable
    {
        public UnsafeList<StoredPersistentId> Key;
        public UnsafeList<Entity> Entity;
        public UnsafeList<byte> Flags;
        public UnsafeList<uint> Generation;
        public UnsafeList<int> FreeList;
        public UnsafeHashMap<StoredPersistentId, int> IndexOf;
        public int Count;

        public bool IsCreated => IndexOf.IsCreated;
        public int SlotCount => Key.Length;

        public static PiStore Create(int initialCapacity, Allocator allocator)
        {
            if (initialCapacity < 1) initialCapacity = 1;
            var store = default(PiStore);
            try
            {
                store.Key = new UnsafeList<StoredPersistentId>(initialCapacity, allocator);
                store.Entity = new UnsafeList<Entity>(initialCapacity, allocator);
                store.Flags = new UnsafeList<byte>(initialCapacity, allocator);
                store.Generation = new UnsafeList<uint>(initialCapacity, allocator);
                store.FreeList = new UnsafeList<int>(16, allocator);
                store.IndexOf = new UnsafeHashMap<StoredPersistentId, int>(initialCapacity, allocator);
                return store;
            }
            catch
            {
                store.Dispose();
                throw;
            }
        }

        public bool Contains(in StoredPersistentId id)
        {
            return IndexOf.ContainsKey(id);
        }

        public bool TryGetSlot(in StoredPersistentId id, out int slot)
        {
            return IndexOf.TryGetValue(id, out slot);
        }

        public bool IsLive(int slot, uint generation)
        {
            return (uint)slot < (uint)Key.Length && Key[slot].IsValid && Generation[slot] == generation;
        }

        public bool TryAdd(in StoredPersistentId id, Entity entity, byte flags, out int slot)
        {
            if (!id.IsValid || IndexOf.ContainsKey(id))
            {
                slot = -1;
                return false;
            }

            // UnsafeHashMap.TryAdd does not grow its allocation. Reserve before extending
            // the slot arrays so an index-capacity failure cannot leave an unindexed slot.
            if (!EnsureIndexCapacity())
            {
                slot = -1;
                return false;
            }

            bool reusedSlot = FreeList.Length > 0;
            if (FreeList.Length > 0)
            {
                int last = FreeList.Length - 1;
                slot = FreeList[last];
                FreeList.RemoveAtSwapBack(last);
                Key[slot] = id;
                Entity[slot] = entity;
                Flags[slot] = flags;
            }
            else
            {
                ReserveOne(ref Key);
                ReserveOne(ref Entity);
                ReserveOne(ref Flags);
                ReserveOne(ref Generation);
                slot = Key.Length;
                Key.Add(id);
                Entity.Add(entity);
                Flags.Add(flags);
                Generation.Add(0);
            }

            if (!IndexOf.TryAdd(id, slot))
            {
                if (reusedSlot)
                {
                    Key[slot] = default;
                    Entity[slot] = default;
                    Flags[slot] = 0;
                    FreeList.Add(slot);
                }
                else
                {
                    Key.RemoveAtSwapBack(slot);
                    Entity.RemoveAtSwapBack(slot);
                    Flags.RemoveAtSwapBack(slot);
                    Generation.RemoveAtSwapBack(slot);
                }
                slot = -1;
                return false;
            }
            Count++;
            return true;
        }

        private bool EnsureIndexCapacity()
        {
            int current = IndexOf.Capacity;
            if (IndexOf.Count < current) return true;
            if (current >= UnsafeHashMap<StoredPersistentId, int>.MaxCapacity) return false;

            int maximum = UnsafeHashMap<StoredPersistentId, int>.MaxCapacity;
            int next = current > maximum / 2 ? maximum : current * 2;
            if (next <= current) return false;
            IndexOf.Capacity = next;
            return true;
        }

        /// <summary>Reserves the peak PI slots, including free-list writes during rollback.</summary>
        internal bool TryReserve(int insertions, int releases)
        {
            if (insertions < 0 || releases < 0) throw new ArgumentOutOfRangeException();
            long peakLive = (long)Count + insertions;
            long peakSlots = (long)SlotCount + Math.Max(0, insertions - FreeList.Length);
            int maximum = UnsafeHashMap<StoredPersistentId, int>.MaxCapacity;
            if (peakLive > maximum || peakSlots > maximum) return false;

            int freeCapacity = (int)Math.Min(peakSlots, (long)FreeList.Length + releases + insertions);
            Reserve(ref Key, (int)peakSlots);
            Reserve(ref Entity, (int)peakSlots);
            Reserve(ref Flags, (int)peakSlots);
            Reserve(ref Generation, (int)peakSlots);
            Reserve(ref FreeList, freeCapacity);
            if (IndexOf.Capacity < peakLive) IndexOf.Capacity = (int)peakLive;
            return true;
        }

        internal bool TryRebindDestroyed(int slot, Entity entity, byte flags)
        {
            if ((uint)slot >= (uint)Key.Length || !Key[slot].IsValid ||
                (Flags[slot] & PiFlags.Exists) != 0 || Generation[slot] == uint.MaxValue) return false;
            Generation[slot]++;
            Entity[slot] = entity;
            Flags[slot] = flags;
            return true;
        }

        public bool Remove(int slot)
        {
            if ((uint)slot >= (uint)Key.Length || !Key[slot].IsValid) return false;
            bool reusable = Generation[slot] != uint.MaxValue;
            if (reusable) ReserveOne(ref FreeList);
            IndexOf.Remove(Key[slot]);
            Key[slot] = default;
            Entity[slot] = default;
            Flags[slot] = 0;
            if (reusable)
            {
                Generation[slot]++;
                FreeList.Add(slot);
            }
            Count--;
            return true;
        }

        internal bool RestoreReleased(in PiStateRecord original)
        {
            int slot = original.Slot;
            if (!original.Id.IsValid || (uint)slot >= (uint)SlotCount || Key[slot].IsValid) return false;
            bool retired = original.Generation == uint.MaxValue;
            if (Generation[slot] != (retired ? uint.MaxValue : original.Generation + 1)) return false;
            int index = FreeList.Length - 1;
            while (index >= 0 && FreeList[index] != slot) index--;
            if (retired != (index < 0) || !IndexOf.TryAdd(original.Id, slot)) return false;
            if (!retired) FreeList.RemoveAt(index);
            Key[slot] = original.Id;
            Entity[slot] = original.Entity;
            Flags[slot] = original.Flags;
            Generation[slot] = original.Generation;
            Count++;
            return true;
        }

        private static void ReserveOne<T>(ref UnsafeList<T> list) where T : unmanaged
        {
            if (list.Length == list.Capacity) list.Capacity = checked(list.Length + 1);
        }

        private static void Reserve<T>(ref UnsafeList<T> list, int capacity) where T : unmanaged
        {
            if (list.Capacity < capacity) list.Capacity = capacity;
        }

        public void Dispose()
        {
            if (Key.IsCreated) Key.Dispose();
            if (Entity.IsCreated) Entity.Dispose();
            if (Flags.IsCreated) Flags.Dispose();
            if (Generation.IsCreated) Generation.Dispose();
            if (FreeList.IsCreated) FreeList.Dispose();
            if (IndexOf.IsCreated) IndexOf.Dispose();
            Count = 0;
        }
    }
}
