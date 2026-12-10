using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;

namespace ECSave.Dod.Store
{
    /// <summary>Builds the runtime-Entity to saved EntityIndex lookup shared by A4 jobs.</summary>
    internal static class ApplyTargetMap
    {
        /// <summary>
        /// Fills a caller-owned map for Update/Create entries. Skip/Delete entries are excluded.
        /// Insufficient capacity, duplicate targets, or invalid targets fail before an apply job is scheduled.
        /// </summary>
        public static bool TryBuild(in ApplyPlan plan, ref UnsafeHashMap<Entity, int> entityIndices,
            out int failedEntry)
        {
            failedEntry = -1;
            if (!entityIndices.IsCreated || !plan.Entries.IsCreated)
                return false;

            entityIndices.Clear();
            int required = 0;
            for (int i = 0; i < plan.Entries.Length; i++)
            {
                PlanAction action = plan.Entries[i].Action;
                if (action == PlanAction.Update || action == PlanAction.Create) required++;
            }
            if (required > entityIndices.Capacity)
            {
                int included = 0;
                for (int i = 0; i < plan.Entries.Length; i++)
                {
                    PlanAction action = plan.Entries[i].Action;
                    if (action != PlanAction.Update && action != PlanAction.Create) continue;
                    if (included++ == entityIndices.Capacity)
                    {
                        failedEntry = i;
                        break;
                    }
                }
                return false;
            }

            for (int i = 0; i < plan.Entries.Length; i++)
            {
                PlanEntry entry = plan.Entries[i];
                if (entry.Action != PlanAction.Update && entry.Action != PlanAction.Create)
                    continue;

                if (entry.Target == Entity.Null || entry.EntityIndex < 0 ||
                    !entityIndices.TryAdd(entry.Target, entry.EntityIndex))
                {
                    failedEntry = i;
                    entityIndices.Clear();
                    return false;
                }
            }
            return true;
        }

        /// <summary>
        /// Finds the source row for an EntityIndex in a validated section. Section indices are
        /// strictly increasing, so this is logarithmic and needs no per-type lookup allocation.
        /// </summary>
        public static bool TryFindSectionRow(NativeArray<int>.ReadOnly sectionEntityIndices,
            int entityIndex, out int row)
        {
            int low = 0;
            int high = sectionEntityIndices.Length - 1;
            while (low <= high)
            {
                int middle = low + ((high - low) >> 1);
                int candidate = sectionEntityIndices[middle];
                if (candidate == entityIndex)
                {
                    row = middle;
                    return true;
                }
                if (candidate < entityIndex) low = middle + 1;
                else high = middle - 1;
            }

            row = -1;
            return false;
        }

        /// <summary>Joins one runtime target to its source row in a validated section.</summary>
        public static bool TryFindSourceRow(Entity target,
            UnsafeHashMap<Entity, int>.ReadOnly entityIndices,
            NativeArray<int>.ReadOnly sectionEntityIndices,
            out int entityIndex, out int sourceRow)
        {
            sourceRow = -1;
            if (!entityIndices.TryGetValue(target, out entityIndex) || entityIndex < 0)
                return false;
            return TryFindSectionRow(sectionEntityIndices, entityIndex, out sourceRow);
        }
    }
}
