using ECSave.Codec.Store;
using ECSave.Dod.Store;
using ECSave.EcsGateway.Managed;
using Unity.Collections;
using Unity.Entities;

namespace ECSave.Application.Registry
{
    internal static class RegisteredTypeQueries
    {
        internal static int ResolveSingletonCandidate(EntityManager manager, in CompiledRegistryView registry,
            in TypeDescriptor type, out Entity entity)
        {
            entity = Entity.Null;
            if (!TryCreate(manager, registry, type, true, out var query, out var presenceCheck)) return 0;
            using (query) return EcsQueries.ResolveSingletonCandidate(manager, query, presenceCheck, out entity);
        }

        internal static bool TryCreate(EntityManager manager, in CompiledRegistryView registry,
            in TypeDescriptor type, bool requireType, out EntityQuery query, out ComponentType? targetPresenceCheck)
        {
            using var all = new NativeList<ComponentType>(Allocator.Temp);
            using var any = new NativeList<ComponentType>(Allocator.Temp);
            using var none = new NativeList<ComponentType>(Allocator.Temp);
            if ((type.Flags & TypeFlags.HasFilter) != 0)
            {
                var filter = registry.Filters[type.FilterIndex];
                AddTypes(registry.FilterTypeIndices, filter.AllStart, filter.AllCount, all);
                AddTypes(registry.FilterTypeIndices, filter.AnyStart, filter.AnyCount, any);
                AddTypes(registry.FilterTypeIndices, filter.NoneStart, filter.NoneCount, none);
            }
            ComponentType? target = null;
            if (requireType)
                target = type.Kind == TypeKind.ChunkComponent
                    ? EcsTypes.GetChunkComponentQueryType(type.TypeIndex)
                    : EcsTypes.ReadOnlyComponent(type.TypeIndex);
            bool created = EcsQueries.TryCreateMatch(manager, all, any, none, out query,
                out bool requiresTargetPresenceCheck, target);
            targetPresenceCheck = requiresTargetPresenceCheck ? target : null;
            return created;
        }

        internal static bool TryCreateSelection(EntityManager manager, in EntityMatch match, out EntityQuery query)
        {
            using var all = new NativeList<ComponentType>(match.AllTypes.Length, Allocator.Temp);
            using var any = new NativeList<ComponentType>(match.AnyTypes.Length, Allocator.Temp);
            using var none = new NativeList<ComponentType>(match.NoneTypes.Length, Allocator.Temp);
            foreach (var type in match.AllTypes) all.Add(EcsTypes.ReadOnlyComponent(type));
            foreach (var type in match.AnyTypes) any.Add(EcsTypes.ReadOnlyComponent(type));
            foreach (var type in match.NoneTypes) none.Add(EcsTypes.ReadOnlyComponent(type));
            return EcsQueries.TryCreateMatch(manager, all, any, none, out query, out _);
        }

        private static void AddTypes(NativeArray<int>.ReadOnly indices, int start, int count, NativeList<ComponentType> types)
        {
            for (int i = 0; i < count; i++)
                types.Add(EcsTypes.ReadOnlyComponent(indices[start + i]));
        }
    }
}
