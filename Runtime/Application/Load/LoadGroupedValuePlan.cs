using System;
using System.Collections.Generic;
using ECSave.Application.Execution;
using ECSave.Application.Apply;
using ECSave.Codec.Store;
using ECSave.Dod.Store;
using ECSave.EcsGateway.Managed;
using ECSave.Registration;
using Unity.Collections;
using Unity.Entities;

namespace ECSave.Application.Load
{
    internal sealed class LoadGroupedValuePlan
    {
        private readonly PreparedLoad _prepared;
        private readonly IReadOnlyList<IKernelScheduler> _schedulers;

        internal LoadGroupedValuePlan(PreparedLoad prepared, IReadOnlyList<IKernelScheduler> schedulers)
        {
            _prepared = prepared;
            _schedulers = schedulers;
        }

        internal ApplyGroupPreparation Prepare(ApplyContext context, in ApplyPlan plan,
            in CompiledRegistryView registry, BufferScope buffers)
        {
            foreach (var type in registry.Types)
                if (type.Kind == TypeKind.SharedComponent || type.Kind == TypeKind.ChunkComponent)
                    return PrepareGroups(context.Manager, in plan, in registry, buffers);
            return new ApplyGroupPreparation(new RestoreOriginalChunkValuesStep(Array.Empty<ChunkValueApply>()), null);
        }

        private ApplyGroupPreparation PrepareGroups(EntityManager manager, in ApplyPlan plan,
            in CompiledRegistryView registry, BufferScope buffers)
        {
            var shared = new List<SharedValueChange>();
            var chunks = new List<ChunkValueApply>();
            var original = new List<ChunkValueApply>();
            var backups = new List<ChunkValueApply.ChunkBackup>();
            var sections = _prepared.Values.SectionsByType;
            using var indexStorage = new NativeArray<int>(_prepared.SavedEntities.Length, Allocator.Temp);
            var entryByEntity = indexStorage;
            var deletions = buffers.OwnNative(new NativeParallelHashSet<Entity>(plan.Entries.Length, Allocator.Persistent));
            for (int index = 0; index < plan.Entries.Length; index++)
            {
                var entry = plan.Entries[index];
                if (entry.Action == PlanAction.Update || entry.Action == PlanAction.Create)
                    entryByEntity[entry.EntityIndex] = index + 1;
                if (entry.Action == PlanAction.Delete) deletions.Add(entry.Target);
            }

            for (int index = 0; index < registry.TypeCount; index++)
            {
                var type = registry.Types[index];
                var section = sections[index];
                if (type.Kind == TypeKind.SharedComponent && section.Bytes.IsCreated)
                    PrepareShared(manager, in plan, entryByEntity, in section, _prepared.GroupedRuntimeValues[index],
                        in type, (IGroupedValueWriter)_schedulers[index], buffers, shared);
                if (type.Kind != TypeKind.ChunkComponent) continue;

                var writer = (IGroupedValueWriter)_schedulers[index];
                var reader = (IChunkValueReader)_schedulers[index];
                var name = EcsTypes.GetRuntimeTypeName(type.TypeIndex);
                original.Add(ChunkUndoPlanner.Capture(manager, in plan, name, type.TypeIndex, type.RuntimeSize, reader, writer, buffers));
                if (!section.Bytes.IsCreated) continue;
                var pending = buffers.AllocateList<SavedChunkMember>(checked((int)section.Section.TotalElementCount));
                int row = 0;
                for (int group = 0; group < section.Section.Count; group++)
                {
                    int memberCount = section.ReadChunkMemberCount(group);
                    for (int member = 0; member < memberCount; member++, row++)
                    {
                        int planIndex = entryByEntity[section.ReadGroupedEntityIndex(row)] - 1;
                        if (planIndex >= 0) pending.AddNoResize(new SavedChunkMember { PlanEntryIndex = planIndex, GroupIndex = group });
                    }
                }
                if (pending.Length == 0) continue;
                var staged = _prepared.GroupedRuntimeValues[index];
                chunks.Add(new ChunkValueApply(name, writer, staged, type.RuntimeSize, checked((int)section.Section.Count),
                    pending.AsArray(), buffers, plan.Entries));
                backups.Add(ChunkUndoPlanner.ReserveDestinationBackup(name, type.TypeIndex, type.RuntimeSize, pending.Length,
                    reader, writer, buffers));
            }

            return new ApplyGroupPreparation(new RestoreOriginalChunkValuesStep(original),
                new ApplySharedAndChunkValuesStep(shared, chunks, backups, deletions));
        }

        private static void PrepareShared(EntityManager manager, in ApplyPlan plan, NativeArray<int> entryByEntity,
            in DecodeSectionView section, NativeArray<byte> values, in TypeDescriptor type,
            IGroupedValueWriter writer, BufferScope buffers, List<SharedValueChange> changes)
        {
            int valueCount = checked((int)section.Section.ValueCount);
            using var offsetStorage = new NativeArray<int>(checked(valueCount + 1), Allocator.Temp);
            using var cursorStorage = new NativeArray<int>(valueCount, Allocator.Temp);
            var offsets = offsetStorage;
            var cursors = cursorStorage;
            for (int row = 0; row < section.Section.Count; row++)
                if (entryByEntity[section.ReadGroupedEntityIndex(row)] != 0)
                    offsets[section.ReadSharedValueId(row) + 1]++;
            for (int value = 0; value < valueCount; value++)
            {
                offsets[value + 1] += offsets[value];
                cursors[value] = offsets[value];
            }
            if (offsets[valueCount] == 0) return;
            var targets = buffers.AllocateArray<int>(offsets[valueCount], NativeArrayOptions.UninitializedMemory);
            for (int row = 0; row < section.Section.Count; row++)
            {
                int planIndex = entryByEntity[section.ReadGroupedEntityIndex(row)] - 1;
                if (planIndex >= 0) targets[cursors[section.ReadSharedValueId(row)]++] = planIndex;
            }
            for (int value = 0; value < valueCount; value++)
            {
                int count = offsets[value + 1] - offsets[value];
                if (count == 0) continue;
                var batch = targets.GetSubArray(offsets[value], count);
                var forward = new SharedValueBatch(writer, plan.Entries, batch, values, value, type.RuntimeSize, buffers);
                var undo = SharedUndoPlanner.Capture(manager, plan.Entries, batch, type.TypeIndex, type.RuntimeSize, writer, buffers);
                changes.Add(new SharedValueChange(forward, undo));
            }
        }
    }
}
