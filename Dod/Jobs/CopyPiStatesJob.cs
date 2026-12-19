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
    internal struct ComparePiSlotColumnsJob : IJobParallelFor
    {
        internal const int RowsPerBatch = 2048;
        [ReadOnly] internal PiStateSlots Current;
        [ReadOnly] internal NativeArray<StoredPersistentId>.ReadOnly Ids;
        [ReadOnly] internal NativeArray<Entity>.ReadOnly Entities;
        [ReadOnly] internal NativeArray<uint>.ReadOnly Generations;
        [ReadOnly] internal NativeArray<byte>.ReadOnly Flags;
        [WriteOnly] internal NativeArray<byte> Matches;

        public void Execute(int batch)
        {
            int start = batch * RowsPerBatch;
            int count = System.Math.Min(RowsPerBatch, Ids.Length - start);
            Matches[batch] = Equal(Ids, Current.Keys, start, count) && Equal(Entities, Current.Entities, start, count) &&
                Equal(Generations, Current.Generations, start, count) && Equal(Flags, Current.Flags, start, count)
                ? (byte)1 : (byte)0;
        }

        internal static unsafe bool Equal<T>(NativeArray<T>.ReadOnly captured, UnsafeList<T> current, int start, int count)
            where T : unmanaged =>
            count == 0 || UnsafeUtility.MemCmp((T*)captured.GetUnsafeReadOnlyPtr() + start,
                current.Ptr + start, (long)count * sizeof(T)) == 0;
    }

    [BurstCompile]
    internal struct CopyPiSlotColumnsJob : IJobParallelForBatch
    {
        [ReadOnly] internal PiStateSlots Slots;
        [WriteOnly] internal NativeArray<StoredPersistentId> Keys;
        [WriteOnly] internal NativeArray<Entity> Entities;
        [WriteOnly] internal NativeArray<uint> Generations;
        [WriteOnly] internal NativeArray<byte> Flags;

        public void Execute(int startIndex, int count)
        {
            if (count == 0) return;
            Copy(Slots.Keys, Keys, startIndex, count);
            Copy(Slots.Entities, Entities, startIndex, count);
            Copy(Slots.Generations, Generations, startIndex, count);
            Copy(Slots.Flags, Flags, startIndex, count);
        }

        private static unsafe void Copy<T>(UnsafeList<T> source, NativeArray<T> destination, int start, int count)
            where T : unmanaged =>
            UnsafeUtility.MemCpy((T*)destination.GetUnsafePtr() + start, source.Ptr + start, (long)count * sizeof(T));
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
