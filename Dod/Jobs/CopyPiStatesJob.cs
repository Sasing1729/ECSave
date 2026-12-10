using ECSave.Dod.Store;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using Unity.Jobs;

namespace ECSave.Dod.Jobs
{
    internal struct PiStateSlots
    {
        [ReadOnly] internal UnsafeList<StoredPersistentId> Keys;
        [ReadOnly] internal UnsafeList<Entity> Entities;
        [ReadOnly] internal UnsafeList<uint> Generations;
        [ReadOnly] internal UnsafeList<byte> Flags;

        internal PiStateRecord Read(int slot, StoredPersistentId id) => new PiStateRecord(id, Entities[slot], slot, Generations[slot], Flags[slot]);
    }

    [BurstCompile]
    internal struct CopyPiStatesJob : IJob
    {
        [ReadOnly] internal PiStateSlots Slots;
        [WriteOnly] internal NativeArray<PiStateRecord> Destination;

        public void Execute()
        {
            int written = 0;
            for (int slot = 0; slot < Slots.Keys.Length; slot++)
            {
                var id = Slots.Keys[slot];
                if (id.IsValid)
                    Destination[written++] = Slots.Read(slot, id);
            }
        }
    }
}
