using System;
using Unity.Collections;
using Unity.Entities;

namespace ECSave.Dod.Store
{
    internal enum PlanAction : byte { Skip = 0, Update = 1, Create = 2, Delete = 3 }

    internal struct PlanEntry
    {
        public int EntityIndex;
        public Entity Target;
        public PlanAction Action;
        public int BaseSlot;
        public int RowStart, RowCount;
        public int RemoveStart, RemoveCount;
        public int RequiredTypeStart, RequiredTypeCount;
    }

    internal struct ApplyPlan
    {
        public NativeArray<PlanEntry> Entries;
        public NativeArray<int> Rows;
        public NativeArray<int> Removals;
        public NativeArray<int> RequiredTypeIndices;

        internal static Entity ResolveValueTarget(NativeArray<PlanEntry> entries, int entryIndex)
        {
            if ((uint)entryIndex >= (uint)entries.Length)
                throw new ArgumentOutOfRangeException(nameof(entryIndex));
            var entry = entries[entryIndex];
            if (entry.Target == Entity.Null || (entry.Action != PlanAction.Update && entry.Action != PlanAction.Create))
                throw new InvalidOperationException("A value can only be applied to a resolved Update or Create target.");
            return entry.Target;
        }
    }

    internal enum MappingState : byte { None = 0, Mapped = 1, OutOfRegion = 2, Skipped = 3 }

    internal struct MappingTable
    {
        public NativeArray<Entity> RuntimeEntityOf;
        public NativeArray<MappingState> State;
        internal NativeArray<byte> KeepRuntimeIdentity;
    }

    internal enum ExistsState : byte { Exists = 1, Destroyed = 2, Missing = 3 }

    internal struct ExistsResult
    {
        public NativeArray<ExistsState> State;
        public NativeArray<Entity> Entity;
    }
}
