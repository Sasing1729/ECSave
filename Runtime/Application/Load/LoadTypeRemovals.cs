using System;
using ECSave.Application.Execution;
using ECSave.Dod.Store;
using ECSave.EcsGateway.Managed;
using Unity.Collections;
using Unity.Entities;

namespace ECSave.Application.Load
{
    /// <summary>L6 chooses removals using the effective type set already produced by LoadTypeRequirements.</summary>
    internal static class LoadTypeRemovals
    {
        internal static void Populate(EntityManager manager, ref ApplyPlan plan, in CompiledRegistryView registry,
            bool removeMissingFullState, Func<int, int, bool> matchesFilter, Func<int, int, bool> baseCreationHasType,
            BufferScope buffers, UpdateTypeCoverage fullStateCoverage = null)
        {
            var entries = plan.Entries;
            var removals = buffers.AllocateList<int>();
            var updateTypes = new ComponentType[registry.TypeCount];
            var hasUpdateCandidates = new bool?[registry.TypeCount];
            if (fullStateCoverage != null)
            {
                bool anyCandidate = false;
                for (int typeIndex = 0; typeIndex < registry.TypeCount; typeIndex++)
                {
                    if (fullStateCoverage.IsRequiredByEveryUpdate(typeIndex)) continue;
                    var descriptor = registry.Types[typeIndex];
                    if (descriptor.RestoreToExistingSingleton || descriptor.Kind == TypeKind.ChunkComponent ||
                        descriptor.Kind == TypeKind.SharedComponent) continue;
                    var type = EcsTypes.GetLoadComponentType(descriptor.Kind, descriptor.TypeIndex);
                    updateTypes[typeIndex] = type;
                    bool present = EcsQueries.HasValueApplyCandidates(manager, type);
                    hasUpdateCandidates[typeIndex] = present;
                    anyCandidate |= present;
                }
                if (!anyCandidate)
                {
                    plan.Removals = removals.AsArray();
                    return;
                }
            }
            using var rangeStorage = new NativeArray<int>(checked(entries.Length + 1), Allocator.Temp);
            var starts = rangeStorage;
            for (int i = 0; i < entries.Length; i++)
            {
                starts[i] = removals.Length;
                var entry = entries[i];
                bool isDelta = entry.BaseSlot >= 0;
                if (entry.Action != PlanAction.Update && (entry.Action != PlanAction.Create || !isDelta)) continue;
                if (!isDelta && !removeMissingFullState) continue;
                int required = entry.RequiredTypeStart;
                int end = checked(required + entry.RequiredTypeCount);
                for (int typeIndex = 0; typeIndex < registry.TypeCount; typeIndex++)
                {
                    if (required < end && plan.RequiredTypeIndices[required] == typeIndex)
                    {
                        required++;
                        continue;
                    }
                    var descriptor = registry.Types[typeIndex];
                    if (descriptor.RestoreToExistingSingleton) continue;
                    if (descriptor.Kind == TypeKind.ChunkComponent || (!isDelta && descriptor.Kind == TypeKind.SharedComponent)) continue;
                    if (!isDelta && (descriptor.Flags & TypeFlags.HasFilter) != 0)
                    {
                        if (matchesFilter == null) throw new ArgumentNullException(nameof(matchesFilter));
                        if (!matchesFilter(entry.EntityIndex, typeIndex)) continue;
                    }

                    if (entry.Action == PlanAction.Create)
                    {
                        if ((baseCreationHasType ?? throw new ArgumentNullException(nameof(baseCreationHasType)))(entry.BaseSlot, typeIndex))
                            removals.Add(typeIndex);
                        continue;
                    }

                    if (!hasUpdateCandidates[typeIndex].HasValue)
                    {
                        var type = EcsTypes.GetLoadComponentType(descriptor.Kind, descriptor.TypeIndex);
                        updateTypes[typeIndex] = type;
                        hasUpdateCandidates[typeIndex] = EcsQueries.HasValueApplyCandidates(manager, type);
                    }
                    if (hasUpdateCandidates[typeIndex] == true && EcsStructural.HasLoadType(manager, entry.Target, updateTypes[typeIndex]))
                        removals.Add(typeIndex);
                }
            }

            starts[entries.Length] = removals.Length;
            for (int i = 0; i < entries.Length; i++)
            {
                var entry = entries[i];
                entry.RemoveStart = starts[i];
                entry.RemoveCount = starts[i + 1] - starts[i];
                entries[i] = entry;
            }
            plan.Removals = removals.AsArray();
        }
    }
}
