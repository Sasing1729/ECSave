using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using ECSave.Application.Execution;
using ECSave.Dod.Store;
using ECSave.EcsGateway.Managed;
using Unity.Collections;
using Unity.Entities;

namespace ECSave.Application.Apply
{
    /// <summary>Prepares ordinary A1 creation and the A2 additions from the L6 type requirements.</summary>
    internal sealed class LoadTypeSteps
    {
        internal IApplyStep CreateEntities { get; }
        internal IApplyStep AddMissingTypes { get; }
        internal bool NeedsBaseSourceCreation { get; }

        internal static bool OnlyRequiresCapturedTypes(in ApplyPlan plan, IReadOnlyList<LoadValueSection> sections)
        {
            var required = new int[sections.Count];
            for (int i = 0; i < required.Length; i++)
            {
                required[i] = sections[i].RegistryIndex;
                if (i > 0 && required[i - 1] >= required[i]) return false;
            }
            var entries = plan.Entries;
            var indices = plan.RequiredTypeIndices;
            int removalLength = plan.Removals.Length;
            for (int i = 0; i < entries.Length; i++)
            {
                var entry = entries[i];
                if (entry.Action != PlanAction.Update || entry.RemoveCount != 0 ||
                    (uint)entry.RemoveStart > (uint)removalLength ||
                    entry.RequiredTypeCount != required.Length || entry.RequiredTypeStart < 0 ||
                    entry.RequiredTypeStart > indices.Length - required.Length)
                    return false;
                for (int j = 0; j < required.Length; j++)
                    if (indices[entry.RequiredTypeStart + j] != required[j])
                        return false;
            }
            return true;
        }

        internal LoadTypeSteps(EntityManager manager, in ApplyPlan plan, in CompiledRegistryView registry,
            BufferScope buffers)
        {
            var create = new Dictionary<PlanEntry, List<int>>(new RequiredTypesComparer(plan.RequiredTypeIndices));
            var add = new SortedDictionary<int, List<int>>();
            for (int i = 0; i < plan.Entries.Length; i++)
            {
                var entry = plan.Entries[i];
                if (entry.Action != PlanAction.Update && entry.Action != PlanAction.Create) continue;
                ValidateTypes(in plan, in registry, in entry);

                if (entry.Action == PlanAction.Create && entry.BaseSlot < 0)
                {
                    if (entry.Target != Entity.Null)
                        throw new ArgumentException("An ordinary Create entry already has a target.", nameof(plan));
                    if (!create.TryGetValue(entry, out var entries)) create.Add(entry, entries = new List<int>());
                    entries.Add(i);
                    continue;
                }

                NeedsBaseSourceCreation |= entry.Action == PlanAction.Create;
                for (int j = 0; j < entry.RequiredTypeCount; j++)
                {
                    int index = plan.RequiredTypeIndices[entry.RequiredTypeStart + j];
                    if (!add.TryGetValue(index, out var entries)) add.Add(index, entries = new List<int>());
                    entries.Add(i);
                }
            }

            var creations = new List<CreateBatch>(create.Count);
            foreach (var pair in create)
            {
                var types = new ComponentType[pair.Key.RequiredTypeCount];
                for (int j = 0; j < types.Length; j++)
                    types[j] = GetType(in registry, plan.RequiredTypeIndices[pair.Key.RequiredTypeStart + j]);
                creations.Add(new CreateBatch(EcsStructural.CreateLoadArchetype(manager, types), pair.Value,
                    buffers.AllocateArray<Entity>(pair.Value.Count)));
            }

            var additions = new List<AddBatch>(add.Count);
            foreach (var pair in add)
                additions.Add(new AddBatch(GetType(in registry, pair.Key), pair.Value,
                    buffers.AllocateArray<Entity>(pair.Value.Count)));

            CreateEntities = new CreateStep(plan.Entries, creations);
            AddMissingTypes = new AddStep(plan.Entries, additions, buffers.OwnNative(
                new NativeParallelHashSet<Entity>(plan.Entries.Length, Allocator.Persistent)));
        }

        private static void ValidateTypes(in ApplyPlan plan, in CompiledRegistryView registry, in PlanEntry entry)
        {
            int start = entry.RequiredTypeStart;
            int count = entry.RequiredTypeCount;
            if (start < 0 || count < 0 || count > plan.RequiredTypeIndices.Length - start)
                throw new ArgumentException("An entity has an invalid required type range.", nameof(plan));

            int previous = -1;
            for (int j = 0; j < count; j++)
            {
                int type = plan.RequiredTypeIndices[start + j];
                if (type <= previous || type >= registry.TypeCount)
                    throw new ArgumentException("Required types must be unique registry indices in ascending order.", nameof(plan));
                previous = type;
            }
        }

        private static ComponentType GetType(in CompiledRegistryView registry, int index)
        {
            var type = registry.Types[index];
            return EcsTypes.GetLoadComponentType(type.Kind, type.TypeIndex);
        }

        private sealed class RequiredTypesComparer : IEqualityComparer<PlanEntry>
        {
            private readonly NativeArray<int> _types;

            internal RequiredTypesComparer(NativeArray<int> types) => _types = types;

            public bool Equals(PlanEntry x, PlanEntry y)
            {
                if (x.RequiredTypeCount != y.RequiredTypeCount) return false;
                for (int i = 0; i < x.RequiredTypeCount; i++)
                    if (_types[x.RequiredTypeStart + i] != _types[y.RequiredTypeStart + i]) return false;
                return true;
            }

            public int GetHashCode(PlanEntry entry)
            {
                int hash = 17;
                for (int i = 0; i < entry.RequiredTypeCount; i++)
                    hash = unchecked(hash * 31 + _types[entry.RequiredTypeStart + i]);
                return hash;
            }
        }

        private sealed class CreateBatch
        {
            internal readonly EntityArchetype Archetype;
            internal readonly List<int> EntryIndices;
            internal readonly NativeArray<Entity> Entities;

            internal CreateBatch(EntityArchetype archetype, List<int> entryIndices, NativeArray<Entity> entities)
            {
                Archetype = archetype;
                EntryIndices = entryIndices;
                Entities = entities;
            }
        }

        private sealed class CreateStep : IApplyStep
        {
            private NativeArray<PlanEntry> _entries;
            private readonly List<CreateBatch> _batches;
            private int _started;

            internal CreateStep(NativeArray<PlanEntry> entries, List<CreateBatch> batches)
            {
                _entries = entries;
                _batches = batches;
            }

            public StepResult Apply(ApplyContext context)
            {
                foreach (var batch in _batches)
                {
                    _started++;
                    EcsStructural.CreateEntities(context.Manager, batch.Archetype, batch.Entities);
                    for (int i = 0; i < batch.EntryIndices.Count; i++) SetTarget(batch.EntryIndices[i], batch.Entities[i]);
                }
                return StepResult.Success;
            }

            public void Undo(ApplyContext context)
            {
                Exception failure = null;
                for (int i = _started - 1; i >= 0; i--)
                {
                    var batch = _batches[i];
                    for (int j = batch.Entities.Length - 1; j >= 0; j--)
                    {
                        var entity = batch.Entities[j];
                        if (entity == Entity.Null) continue;
                        try
                        {
                            if (EcsStructural.EntityExists(context.Manager, entity))
                                EcsStructural.DestroyCreatedLoadEntity(context.Manager, entity);
                            SetTarget(batch.EntryIndices[j], Entity.Null);
                        }
                        catch (Exception error) { failure ??= error; }
                    }
                }
                if (failure != null) ExceptionDispatchInfo.Capture(failure).Throw();
            }

            private void SetTarget(int index, Entity entity)
            {
                var entry = _entries[index];
                entry.Target = entity;
                _entries[index] = entry;
            }
        }

        private sealed class AddBatch
        {
            internal readonly ComponentType Type;
            internal readonly List<int> EntryIndices;
            internal NativeArray<Entity> Candidates;
            internal int Attempted;

            internal AddBatch(ComponentType type, List<int> entryIndices, NativeArray<Entity> candidates)
            {
                Type = type;
                EntryIndices = entryIndices;
                Candidates = candidates;
            }
        }

        private sealed class AddStep : IApplyStep
        {
            private readonly NativeArray<PlanEntry> _entries;
            private readonly List<AddBatch> _batches;
            private NativeParallelHashSet<Entity> _unique;

            internal AddStep(NativeArray<PlanEntry> entries, List<AddBatch> batches, NativeParallelHashSet<Entity> unique)
            {
                _entries = entries;
                _batches = batches;
                _unique = unique;
            }

            public StepResult Apply(ApplyContext context)
            {
                using var timing = LoadApplyRunner.AddTypes.Auto();
                var manager = context.Manager;
                foreach (var batch in _batches)
                {
                    int count = 0;
                    _unique.Clear();
                    foreach (int index in batch.EntryIndices)
                    {
                        var entity = _entries[index].Target;
                        if (!EcsStructural.EntityExists(manager, entity) || !_unique.Add(entity))
                            throw new InvalidOperationException("A type addition requires a unique live target.");
                        if (!EcsStructural.HasLoadType(manager, entity, batch.Type)) batch.Candidates[count++] = entity;
                    }
                    if (count == 0) continue;
                    if (!batch.Type.IsChunkComponent)
                    {
                        batch.Attempted = count;
                        EcsStructural.AddComponent(manager, batch.Candidates.GetSubArray(0, count), batch.Type);
                        continue;
                    }
                    for (int i = 0; i < count; i++)
                    {
                        batch.Attempted++;
                        if (!EcsStructural.AddLoadType(manager, batch.Candidates[i], batch.Type))
                            throw new InvalidOperationException("The required Chunk Component was not added.");
                    }
                }
                return StepResult.Success;
            }

            public void Undo(ApplyContext context)
            {
                var manager = context.Manager;
                Exception failure = null;
                for (int i = _batches.Count - 1; i >= 0; i--)
                {
                    var batch = _batches[i];
                    for (int j = batch.Attempted - 1; j >= 0; j--)
                    {
                        var entity = batch.Candidates[j];
                        try
                        {
                            if (EcsStructural.HasLoadType(manager, entity, batch.Type))
                                EcsStructural.RemoveLoadType(manager, entity, batch.Type);
                        }
                        catch (Exception error) { failure ??= error; }
                    }
                }
                if (failure != null) ExceptionDispatchInfo.Capture(failure).Throw();
            }
        }
    }
}
