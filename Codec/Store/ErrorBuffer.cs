using Unity.Collections.LowLevel.Unsafe;
using ECSave;

namespace ECSave.Codec.Store
{
    internal struct ErrorRecord
    {
        public ushort Code;
        public ushort Flags;
        public int TypeIndex;
        public int SectionIndex;
        public int FieldIndex;
        public long ItemIndex;
        public long Detail;
    }

    /// <summary>Fixed-capacity append-only error storage shared by DOD jobs.</summary>
    internal unsafe struct ErrorBuffer
    {
        public const int Capacity = 4096;
        internal ErrorRecord* Records;
        internal int* Count;
        internal int* DroppedCount;

        public int WrittenCount => Count == null ? 0 : *Count < Capacity ? *Count : Capacity;
        public int Dropped => DroppedCount == null ? 0 : *DroppedCount;

        public void Reset()
        {
            if (Count != null) *Count = 0;
            if (DroppedCount != null) *DroppedCount = 0;
        }

        internal bool TryWrite(in ErrorRecord record)
        {
            if (Records == null || Count == null || DroppedCount == null) return false;
            int index = new UnsafeAtomicCounter32(Count).Add(1);
            if ((uint)index >= Capacity)
            {
                new UnsafeAtomicCounter32(DroppedCount).Add(1);
                return false;
            }
            Records[index] = record;
            return true;
        }
    }

    /// <summary>One per-field repair counter. The table is immutable while jobs run.</summary>
    internal struct RepairFieldCounter
    {
        public int TypeIndex;
        public int FieldIndex;
        public int Count;
    }

    /// <summary>Caller-owned per-field counters; one counter is provisioned for each repairable field.</summary>
    internal unsafe struct RepairBuffer
    {
        internal RepairFieldCounter* Counters;
        internal int CounterCount;
        internal int* DroppedCount;

        public int Dropped => DroppedCount == null ? 0 : *DroppedCount;

        internal bool TryIncrement(int typeIndex, int fieldIndex)
        {
            if (Counters == null || DroppedCount == null) return false;
            for (int i = 0; i < CounterCount; i++)
            {
                if (Counters[i].TypeIndex != typeIndex || Counters[i].FieldIndex != fieldIndex) continue;
                new UnsafeAtomicCounter32(&Counters[i].Count).Add(1);
                return true;
            }
            new UnsafeAtomicCounter32(DroppedCount).Add(1);
            return false;
        }
    }
}
