using System;
using ECSave.Application.Execution;
using ECSave.Dod.Store;
using ECSave.Dod.Validation;
using Unity.Collections;
using Unity.Entities;

namespace ECSave.Application.Load
{
    /// <summary>Builds the L6 actions from saved rows and the frozen restoration region.</summary>
    internal static class LoadEntityPlan
    {
        internal static ApplyPlan CreateFullState(EntityManager manager, PreparedLoad prepared, LoadStartSnapshot snapshot,
            DeletePolicy policy, in CompiledRegistryView registry, BufferScope buffers)
        {
            var plan = CreateActions(prepared, snapshot, policy, buffers);
            PlanTypeRemovals(manager, prepared, policy, in registry, buffers, ref plan);
            return plan;
        }

        internal static ApplyPlan CreateActions(PreparedLoad prepared, LoadStartSnapshot snapshot, DeletePolicy policy, BufferScope buffers)
        {
            var delta = prepared.Delta;
            var plan = Create(prepared.SavedEntities, in prepared.Mapping, delta?.BaseSlots ?? default, buffers);
            if (policy != DeletePolicy.Merge)
                AppendPolicyDeletions(ref plan, policy, snapshot, snapshot.RegisteredMatches, delta?.ProtectedEntities ?? default, buffers);
            LoadTypeRequirements.Populate(ref plan, prepared.SavedEntities.Length, prepared.Values.SectionsByType, buffers);
            return plan;
        }

        internal static void PlanTypeRemovals(EntityManager manager, PreparedLoad prepared, DeletePolicy policy,
            in CompiledRegistryView registry, BufferScope buffers, ref ApplyPlan plan)
        {
            var delta = prepared.Delta;
            if (policy == DeletePolicy.Merge && delta == null) return;

            var data = prepared.Values.Paths.Schemas.Data;
            using var filterStorage = new NativeArray<int>(registry.TypeCount, Allocator.Temp);
            var filterOffsets = filterStorage;
            foreach (var section in data.Sections)
                if (section.Kind == (ushort)SectionKind.FilterMatch && registry.TryFindByTypeKey(section.TypeKey, out int typeIndex))
                    filterOffsets[typeIndex] = section.PayloadOffset + sizeof(ulong);

            LoadTypeRemovals.Populate(manager, ref plan, in registry, policy != DeletePolicy.Merge, (entityIndex, typeIndex) =>
            {
                int offset = filterOffsets[typeIndex];
                return offset != 0 && (data.Bytes[offset + (entityIndex >> 3)] & (1 << (entityIndex & 7))) != 0;
            }, delta?.PrefabHasType, buffers);
        }

        internal static ApplyPlan Create(NativeArray<SavedEntityRecord>.ReadOnly saved, in MappingTable mapping,
            NativeArray<int>.ReadOnly baseSlots, BufferScope buffers)
        {
            if (!mapping.State.IsCreated || !mapping.RuntimeEntityOf.IsCreated || mapping.State.Length != saved.Length ||
                mapping.RuntimeEntityOf.Length != saved.Length || (baseSlots.IsCreated && baseSlots.Length != saved.Length))
                throw new ArgumentException("The mapping and base slot table must match the saved entity rows.", nameof(mapping));

            var entries = buffers.AllocateArray<PlanEntry>(saved.Length);
            for (int i = 0; i < entries.Length; i++)
            {
                var target = mapping.RuntimeEntityOf[i];
                var entry = new PlanEntry { EntityIndex = i, BaseSlot = -1 };
                switch (mapping.State[i])
                {
                    case MappingState.None:
                        if (saved[i].Exists != 0) entry.Action = PlanAction.Create;
                        break;
                    case MappingState.Mapped:
                        if (target == Entity.Null) throw new ArgumentException("A mapped row requires a runtime entity.", nameof(mapping));
                        entry.Target = target;
                        entry.Action = saved[i].Exists != 0 ? PlanAction.Update : PlanAction.Delete;
                        break;
                    case MappingState.OutOfRegion:
                    case MappingState.Skipped:
                        entry.Target = target;
                        break;
                    default:
                        throw new ArgumentException("The mapping state is invalid.", nameof(mapping));
                }
                if (entry.Action != PlanAction.Skip && saved[i].StateMarker != 0)
                {
                    if (!baseSlots.IsCreated || baseSlots[i] < 0)
                        throw new ArgumentException("A Delta action requires a resolved base slot.", nameof(baseSlots));
                    entry.BaseSlot = baseSlots[i];
                }
                entries[i] = entry;
            }
            return new ApplyPlan { Entries = entries };
        }

        internal static void AppendPolicyDeletions(ref ApplyPlan plan, DeletePolicy policy,
            LoadStartSnapshot start, NativeParallelHashSet<Entity>.ReadOnly registeredMatches,
            NativeParallelHashSet<Entity>.ReadOnly protectedBaseSource, BufferScope buffers)
        {
            if (policy == DeletePolicy.Merge) return;
            if (policy != DeletePolicy.FullRestore && policy != DeletePolicy.FullReplace)
                throw new ArgumentOutOfRangeException(nameof(policy));
            if (start == null) throw new ArgumentNullException(nameof(start));
            var region = start.Region;
            if (!region.IsCreated || (policy == DeletePolicy.FullRestore && !registeredMatches.IsCreated))
                throw new ArgumentException("The deletion policy requires the evaluated restoration region and registered matches.");

            int maximum = checked(plan.Entries.Length + region.Length);
            using var claimed = new NativeParallelHashSet<Entity>(maximum, Allocator.Persistent);
            foreach (var entry in plan.Entries)
                if (entry.Target != Entity.Null) claimed.Add(entry.Target);
            using var deletesStorage = new NativeList<Entity>(Allocator.Persistent);
            var deletes = deletesStorage;
            foreach (var entity in region)
            {
                if (entity == Entity.Null) throw new ArgumentException("The restoration region contains a null entity.", nameof(region));
                if (policy == DeletePolicy.FullRestore && !registeredMatches.Contains(entity)) continue;
                if (start.SingletonMatches.IsCreated && start.SingletonMatches.Contains(entity)) continue;
                if (protectedBaseSource.IsCreated && protectedBaseSource.Contains(entity)) continue;
                if (claimed.Add(entity)) deletes.Add(entity);
            }

            if (deletes.Length == 0) return;
            int originalCount = plan.Entries.Length;
            var entries = buffers.AllocateArray<PlanEntry>(checked(originalCount + deletes.Length));
            NativeArray<PlanEntry>.Copy(plan.Entries, entries, originalCount);
            for (int i = 0; i < deletes.Length; i++)
                entries[originalCount + i] = new PlanEntry { EntityIndex = -1, Target = deletes[i], Action = PlanAction.Delete, BaseSlot = -1 };
            plan.Entries = entries;
        }
    }
}
