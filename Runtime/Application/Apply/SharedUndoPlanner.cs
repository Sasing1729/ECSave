using System;
using System.Collections.Generic;
using ECSave.Application.Execution;
using ECSave.Dod.Store;
using ECSave.EcsGateway.Managed;
using ECSave.Registration;
using Unity.Collections;
using Unity.Entities;

namespace ECSave.Application.Apply
{
    /// <summary>Captures A0 values for existing A6 targets that already have the SharedComponent.</summary>
    internal static class SharedUndoPlanner
    {
        internal static SharedValueBatch[] Capture(EntityManager manager, NativeArray<PlanEntry> entries,
            NativeArray<int> targetIndices, int typeIndex, int stride, IGroupedValueWriter writer, BufferScope buffers)
        {
            var type = EcsTypes.GetLoadComponentType(TypeKind.SharedComponent, typeIndex);
            var handle = EcsStructural.GetSharedLoadHandle(manager, type);
            var groups = new List<List<Entity>>();
            var chunks = new List<ArchetypeChunk>();
            var groupsByIndex = new Dictionary<int, int>();
            foreach (int targetIndex in targetIndices)
            {
                var entry = entries[targetIndex];
                if (entry.Action != PlanAction.Update || !EcsStructural.HasLoadType(manager, entry.Target, type)) continue;
                var chunk = EcsStructural.GetApplyChunk(manager, entry.Target);
                int sharedIndex = EcsStructural.GetSharedLoadIndex(chunk, ref handle);
                if (!groupsByIndex.TryGetValue(sharedIndex, out int group))
                {
                    group = groups.Count;
                    groupsByIndex.Add(sharedIndex, group);
                    groups.Add(new List<Entity>());
                    chunks.Add(chunk);
                }
                groups[group].Add(entry.Target);
            }

            var values = buffers.AllocateArray<byte>(checked(groups.Count * stride));
            var batches = new SharedValueBatch[groups.Count];
            for (int i = 0; i < batches.Length; i++)
            {
                EcsStructural.CopySharedLoadValue(chunks[i], type, ref handle, values, i * stride, stride);
                var targets = buffers.AllocateArray<Entity>(groups[i].Count);
                for (int j = 0; j < targets.Length; j++) targets[j] = groups[i][j];
                batches[i] = new SharedValueBatch(writer, targets, values, i, stride);
            }
            return batches;
        }
    }
}
