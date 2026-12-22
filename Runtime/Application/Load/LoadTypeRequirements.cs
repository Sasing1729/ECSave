using System;
using System.Collections.Generic;
using ECSave.Application.Execution;
using ECSave.Dod.Store;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;

namespace ECSave.Application.Load
{
    internal sealed class UpdateTypeCoverage
    {
        private readonly int[] _requiredCounts;
        private int _updates;

        internal UpdateTypeCoverage(int typeCount) => _requiredCounts = new int[typeCount];

        internal void Record(NativeArray<int> types, int start, int count)
        {
            _updates++;
            for (int i = 0; i < count; i++) _requiredCounts[types[start + i]]++;
        }

        internal void RecordUniformUpdates(NativeArray<int> types, int updates)
        {
            _updates += updates;
            foreach (int type in types) _requiredCounts[type] += updates;
        }

        internal bool IsRequiredByEveryUpdate(int typeIndex) => _requiredCounts[typeIndex] == _updates;
    }

    /// <summary>Builds L6 required type ranges from effective sections and applicable Base State types.</summary>
    [BurstCompile]
    internal static class LoadTypeRequirements
    {
        internal static void Populate(ref ApplyPlan plan, int entityCount,
            IReadOnlyList<DecodeSectionView> sectionsByType, BufferScope buffers, UpdateTypeCoverage coverage = null)
        {
            var entries = plan.Entries;
            if (entries.Length == entityCount && entityCount > 1 && !plan.RequiredTypeIndices.IsCreated &&
                TryShareUpdateTypes(ref plan, sectionsByType, buffers, coverage)) return;

            var baseTypes = plan.RequiredTypeIndices;
            using var entityIndexStorage = new NativeArray<int>(entityCount, Allocator.Persistent);
            using var cursorStorage = new NativeArray<int>(entries.Length, Allocator.Persistent);
            using var startStorage = new NativeArray<int>(checked(entries.Length + 1), Allocator.Persistent);
            var entryByEntity = entityIndexStorage;
            var cursors = cursorStorage;
            var starts = startStorage;

            for (int i = 0; i < entries.Length; i++)
            {
                var entry = entries[i];
                if (entry.Action != PlanAction.Update && entry.Action != PlanAction.Create) continue;
                if ((uint)entry.EntityIndex >= (uint)entityCount || entryByEntity[entry.EntityIndex] != 0)
                    throw new ArgumentException("An applicable entity index is invalid or duplicated.", nameof(plan));
                entryByEntity[entry.EntityIndex] = i + 1;
                if (entry.RequiredTypeStart < 0 || entry.RequiredTypeCount < 0 ||
                    entry.RequiredTypeCount > baseTypes.Length - entry.RequiredTypeStart)
                    throw new ArgumentException("The effective Base State type range is invalid.", nameof(plan));
                for (int j = 0; j < entry.RequiredTypeCount; j++)
                    if ((uint)baseTypes[entry.RequiredTypeStart + j] >= (uint)sectionsByType.Count)
                        throw new ArgumentException("An effective Base State type is not registered.", nameof(plan));
                cursors[i] = entry.RequiredTypeCount;
            }

            Accumulate(sectionsByType, entryByEntity, cursors, default);
            for (int i = 0; i < entries.Length; i++) starts[i + 1] = checked(starts[i] + cursors[i]);
            var required = buffers.AllocateArray<int>(starts[entries.Length], NativeArrayOptions.UninitializedMemory);
            for (int i = 0; i < entries.Length; i++)
            {
                var entry = entries[i];
                int start = starts[i];
                cursors[i] = start;
                if (entry.Action != PlanAction.Update && entry.Action != PlanAction.Create) continue;
                for (int j = 0; j < entry.RequiredTypeCount; j++) required[start + j] = baseTypes[entry.RequiredTypeStart + j];
                cursors[i] += entry.RequiredTypeCount;
            }
            Accumulate(sectionsByType, entryByEntity, cursors, required);

            int length = 0;
            for (int i = 0; i < entries.Length; i++)
            {
                int start = starts[i];
                int count = starts[i + 1] - start;
                var entry = entries[i];
                entry.RequiredTypeStart = length;
                if (count > 1) required.GetSubArray(start, count).Sort();
                for (int j = start; j < start + count; j++)
                {
                    int type = required[j];
                    if (j == start || type != required[length - 1]) required[length++] = type;
                }
                entry.RequiredTypeCount = length - entry.RequiredTypeStart;
                if (entry.Action == PlanAction.Update)
                    coverage?.Record(required, entry.RequiredTypeStart, entry.RequiredTypeCount);
                entries[i] = entry;
            }
            plan.RequiredTypeIndices = required.GetSubArray(0, length);
        }

        private static unsafe bool TryShareUpdateTypes(ref ApplyPlan plan, IReadOnlyList<DecodeSectionView> sections,
            BufferScope buffers, UpdateTypeCoverage coverage)
        {
            var entries = plan.Entries;
            int count = 0;
            for (int type = 0; type < sections.Count; type++)
            {
                var section = sections[type];
                if (section.Section.Kind == 0) continue;
                if (!CoversEveryEntityInOrder(&section, entries.Length)) return false;
                count++;
            }
            if (!AssignUniformRange((PlanEntry*)entries.GetUnsafePtr(), entries.Length, count)) return false;
            var types = buffers.AllocateArray<int>(count, NativeArrayOptions.UninitializedMemory);
            int cursor = 0;
            for (int type = 0; type < sections.Count; type++)
                if (sections[type].Section.Kind != 0) types[cursor++] = type;
            coverage?.RecordUniformUpdates(types, entries.Length);
            plan.RequiredTypeIndices = types;
            return true;
        }

        [BurstCompile]
        internal static unsafe bool CoversEveryEntityInOrder(DecodeSectionView* section, int length) =>
            section->CoversEveryEntityInOrder(length);

        [BurstCompile]
        internal static unsafe bool AssignUniformRange(PlanEntry* entries, int length, int typeCount)
        {
            for (int i = 0; i < length; i++)
                if (entries[i].Action != PlanAction.Update || entries[i].EntityIndex != i ||
                    entries[i].RequiredTypeStart != 0 || entries[i].RequiredTypeCount != 0) return false;
            for (int i = 0; i < length; i++) entries[i].RequiredTypeCount = typeCount;
            return true;
        }

        private static void Accumulate(IReadOnlyList<DecodeSectionView> sections, NativeArray<int> entryByEntity,
            NativeArray<int> cursors, NativeArray<int> destination)
        {
            for (int type = 0; type < sections.Count; type++)
            {
                var section = sections[type];
                if (section.Section.Kind == 0) continue;
                if (!section.AccumulateRequiredType(type, entryByEntity, cursors, destination))
                    throw new ArgumentException("An effective section has an invalid entity index range.", nameof(sections));
            }
        }
    }
}
