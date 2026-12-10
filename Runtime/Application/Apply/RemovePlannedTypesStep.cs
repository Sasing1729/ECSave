using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using ECSave.Application.Execution;
using ECSave.Dod.Store;
using ECSave.EcsGateway.Managed;
using ECSave.Registration;
using Unity.Collections;
using Unity.Entities;

namespace ECSave.Application.Apply
{
    /// <summary>A3 applies the L6 removal plan. Its undo values are captured in A0.</summary>
    internal sealed class RemovePlannedTypesStep : IApplyStep
    {
        private sealed class Removal
        {
            internal int EntryIndex, Stride;
            internal ComponentType Type;
            internal bool HasOriginal, Enabled;
            internal NativeArray<byte> Original;
            internal SharedValueBatch? Shared;
            internal Entity AttemptedTarget;
        }

        private sealed class RemovalBatch
        {
            internal readonly List<Removal> Removals = new List<Removal>();
            internal readonly ComponentType Type;
            internal NativeArray<Entity> Targets;

            internal RemovalBatch(ComponentType type) => Type = type;
        }

        private readonly NativeArray<PlanEntry> _entries;
        private readonly List<RemovalBatch> _batches;
        private NativeParallelHashSet<Entity> _unique;

        internal RemovePlannedTypesStep(EntityManager manager, in ApplyPlan plan, in CompiledRegistryView registry,
            BufferScope buffers, Func<int, IGroupedValueWriter> getSharedWriter)
        {
            _entries = plan.Entries;
            var batches = new SortedDictionary<int, RemovalBatch>();
            for (int i = 0; i < _entries.Length; i++)
            {
                var entry = _entries[i];
                if (entry.RemoveStart < 0 || entry.RemoveCount < 0 || entry.RemoveCount > plan.Removals.Length - entry.RemoveStart)
                    throw new ArgumentException("An entity has an invalid removal range.", nameof(plan));
                if (entry.RemoveCount == 0) continue;
                if (entry.Action != PlanAction.Update && entry.Action != PlanAction.Create)
                    throw new ArgumentException("A removal requires an Update or Create target.", nameof(plan));
                int previous = -1;
                for (int j = 0; j < entry.RemoveCount; j++)
                {
                    int typeIndex = plan.Removals[entry.RemoveStart + j];
                    if (typeIndex <= previous || typeIndex >= registry.TypeCount)
                        throw new ArgumentException("Removal types must be unique registry indices in ascending order.", nameof(plan));
                    previous = typeIndex;
                    var descriptor = registry.Types[typeIndex];
                    if (descriptor.Kind == TypeKind.ChunkComponent)
                        throw new ArgumentException("Chunk Component cannot be removed by A3.", nameof(plan));
                    if (!batches.TryGetValue(typeIndex, out var batch))
                    {
                        batch = new RemovalBatch(EcsTypes.GetLoadComponentType(descriptor.Kind, descriptor.TypeIndex));
                        batches.Add(typeIndex, batch);
                    }
                    var type = batch.Type;
                    var removal = new Removal { EntryIndex = i, Type = type, Stride = descriptor.RuntimeSize };
                    if (entry.Action == PlanAction.Update && EcsStructural.HasLoadType(manager, entry.Target, type))
                        Capture(manager, entry.Target, removal, typeIndex, getSharedWriter, buffers);
                    batch.Removals.Add(removal);
                }
            }
            _batches = new List<RemovalBatch>(batches.Values);
            int maximumBatch = 0;
            foreach (var batch in _batches)
            {
                batch.Targets = buffers.AllocateArray<Entity>(batch.Removals.Count);
                maximumBatch = Math.Max(maximumBatch, batch.Removals.Count);
            }
            if (maximumBatch != 0)
                _unique = buffers.OwnNative(new NativeParallelHashSet<Entity>(maximumBatch, Allocator.Persistent));
        }

        private static void Capture(EntityManager manager, Entity entity, Removal removal, int typeIndex,
            Func<int, IGroupedValueWriter> getSharedWriter, BufferScope buffers)
        {
            removal.HasOriginal = true;
            if (removal.Type.TypeIndex.IsSharedComponentType)
            {
                var writer = getSharedWriter?.Invoke(typeIndex) ??
                    throw new InvalidOperationException("A SharedComponent removal requires a registered value writer.");
                var values = buffers.AllocateArray<byte>(removal.Stride);
                var targets = buffers.AllocateArray<Entity>(1);
                targets[0] = entity;
                var handle = EcsStructural.GetSharedLoadHandle(manager, removal.Type);
                EcsStructural.CopySharedLoadValue(EcsStructural.GetApplyChunk(manager, entity), removal.Type,
                    ref handle, values, 0, removal.Stride);
                removal.Shared = new SharedValueBatch(writer, targets, values, 0, removal.Stride);
                return;
            }
            int length = EcsRemovedValues.Measure(manager, entity, removal.Type, removal.Stride);
            removal.Original = buffers.AllocateArray<byte>(length);
            removal.Enabled = EcsRemovedValues.Capture(manager, entity, removal.Type, removal.Stride, removal.Original);
        }

        public StepResult Apply(ApplyContext context)
        {
            var manager = context.Manager;
            foreach (var batch in _batches)
            {
                int count = 0;
                _unique.Clear();
                foreach (var removal in batch.Removals)
                {
                    var entity = ApplyPlan.ResolveValueTarget(_entries, removal.EntryIndex);
                    if (!EcsStructural.EntityExists(manager, entity) || !_unique.Add(entity))
                        throw new InvalidOperationException("A removal requires a unique live target.");
                    if (!EcsStructural.HasLoadType(manager, entity, batch.Type)) continue;
                    if (_entries[removal.EntryIndex].Action == PlanAction.Update && !removal.HasOriginal)
                        throw new InvalidOperationException("A removal target has no original value to restore.");
                    removal.AttemptedTarget = entity;
                    batch.Targets[count++] = entity;
                }
                if (count != 0) EcsStructural.RemoveComponent(manager, batch.Targets.GetSubArray(0, count), batch.Type);
            }
            return StepResult.Success;
        }

        public void Undo(ApplyContext context)
        {
            var manager = context.Manager;
            Exception failure = null;
            for (int i = _batches.Count - 1; i >= 0; i--)
            {
                var removals = _batches[i].Removals;
                for (int j = removals.Count - 1; j >= 0; j--)
                {
                    var removal = removals[j];
                    var entity = removal.AttemptedTarget;
                    // A1 destroys newly created entities. A0 has no original values for them.
                    if (entity == Entity.Null || !removal.HasOriginal) continue;
                    try { Restore(context, removal, entity); }
                    catch (Exception error) { failure ??= error; }
                }
            }
            if (failure != null) ExceptionDispatchInfo.Capture(failure).Throw();
        }

        private static void Restore(ApplyContext context, Removal removal, Entity entity)
        {
            var manager = context.Manager;
            if (!EcsStructural.EntityExists(manager, entity))
                throw new InvalidOperationException("The removal target disappeared before rollback.");
            if (EcsStructural.HasLoadType(manager, entity, removal.Type)) return;
            if (!EcsStructural.AddLoadType(manager, entity, removal.Type))
                throw new InvalidOperationException("The removed type could not be re-added.");
            if (removal.Shared.HasValue)
                removal.Shared.Value.Write(manager, in context.Section);
            else
                EcsRemovedValues.Restore(manager, entity, removal.Type, removal.Stride, removal.Original, removal.Enabled);
        }
    }
}
