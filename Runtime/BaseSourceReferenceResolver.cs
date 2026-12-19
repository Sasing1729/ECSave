using System.Collections.Generic;
using ECSave.Application.Execution;
using ECSave.Codec;
using ECSave.Codec.Store;
using ECSave.Dod.Store;
using ECSave.Dod.Validation;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;

namespace ECSave
{
    internal static class BaseSourceReferenceResolver
    {
        internal static EntityIdMap PrefabReferenceIds(List<DeltaBaseline> baselines, int entityCount, in EntityIdMap shared, in SavedDeltaLocation location, BufferScope scratch)
        {
            var positions = scratch.OwnNative(new UnsafeHashMap<Entity, int>(entityCount, Allocator.Persistent));
            foreach (var entry in shared.Positions) positions.TryAdd(entry.Key, entry.Value);
            foreach (var member in baselines)
                if (member.Template != Entity.Null && member.Location.Source == location.Source &&
                    member.Location.InstanceKey == location.InstanceKey)
                    positions[member.Template] = member.Location.EntityIndex;
            var result = shared;
            result.Positions = positions.AsReadOnly();
            return result;
        }

        internal static EntityIdMap BuildReferenceIds(List<DeltaBaseline> baselines, NativeArray<int> slots, int entityCount,
            in CompiledRegistryView registry, in MappingTable mapping, BufferScope buffers)
        {
            var positions = buffers.OwnNative(new UnsafeHashMap<Entity, int>(entityCount, Allocator.Persistent));
            for (int index = 0; index < entityCount; index++)
            {
                if (mapping.RuntimeEntityOf[index] != Entity.Null) positions.TryAdd(mapping.RuntimeEntityOf[index], index);
                int slot = slots[index];
                if (slot >= 0 && baselines[slot].Target != Entity.Null) positions.TryAdd(baselines[slot].Target, index);
            }
            var descriptors = buffers.OwnNative(new UnsafeHashMap<int, TypeDescriptor>(registry.TypeCount, Allocator.Persistent));
            foreach (var type in registry.Types) descriptors.TryAdd(type.TypeIndex, type);
            return new EntityIdMap { Positions = positions.AsReadOnly(), DescriptorsByTypeIndex = descriptors.AsReadOnly(),
                References = registry.Refs.IsCreated ? registry.Refs : buffers.AllocateArray<EntityRefDescriptor>(0).AsReadOnly() };
        }
    }
}
