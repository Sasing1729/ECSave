using System;
using Unity.Collections;
using Unity.Entities;
using ECSave.EcsGateway.Unmanaged;

namespace ECSave.EcsGateway.Managed
{
    /// <summary>Creates World-specific queries from runtime ComponentType lists.</summary>
    internal static class EcsQueries
    {
        internal static void Dispose(EntityQuery query) => query.Dispose();

        internal static bool TryCopyWholeChunkCounts(EntityQuery query, NativeArray<int> counts)
        {
            using var chunks = query.ToArchetypeChunkArray(Allocator.Temp);
            if (chunks.Length != counts.Length) return false;

            for (int index = 0; index < chunks.Length; index++)
                counts[index] = chunks[index].Count;
            return true;
        }

        internal static EntityQuery CreateNewTrackingTargets(EntityManager manager, ref NativeList<ComponentType> trackableTypes)
        {
            using var builder = new EntityQueryBuilder(Allocator.Temp);
            return builder.WithAny(ref trackableTypes).WithNone<ECSaveTracked, Prefab, ChunkHeader>()
                .WithOptions(EntityQueryOptions.IncludeDisabledEntities | EntityQueryOptions.IgnoreComponentEnabledState)
                .Build(manager);
        }

        internal static EntityQuery CreateDestroyedTrackingTargets(EntityManager manager)
        {
            using var builder = new EntityQueryBuilder(Allocator.Temp);
            return builder.WithAll<ECSaveTracked>().WithNone<ECSaveAlive>()
                .WithOptions(EntityQueryOptions.IncludeDisabledEntities).Build(manager);
        }

        internal static EntityQuery CreateTrackingObservationQuery(EntityManager manager)
        {
            using var builder = new EntityQueryBuilder(Allocator.Temp);
            return builder.WithAll<ECSaveTracked>().WithOptions(EntityQueryOptions.IncludeDisabledEntities |
                EntityQueryOptions.IncludePrefab | EntityQueryOptions.IncludeSystems | EntityQueryOptions.IncludeMetaChunks |
                EntityQueryOptions.IgnoreComponentEnabledState).Build(manager);
        }

        internal static EntityQuery CreateLoadMappingTargets(EntityManager manager)
        {
            using var builder = new EntityQueryBuilder(Allocator.Temp);
            const EntityQueryOptions options = EntityQueryOptions.IncludeDisabledEntities | EntityQueryOptions.IgnoreComponentEnabledState;
            return builder.WithNone<Prefab, ChunkHeader, ECSaveTracked>().WithOptions(options)
                .AddAdditionalQuery()
                .WithAll<ECSaveTracked, ECSaveAlive>().WithNone<Prefab, ChunkHeader>().WithOptions(options)
                .Build(manager);
        }

        internal static NativeArray<Entity> ReadLoadRegion(EntityManager manager, EntityQuery query, Allocator allocator = Allocator.Temp)
        {
            if (!manager.IsQueryValid(query))
                throw new ArgumentException("The restoration query must belong to the Load World and be valid.", nameof(query));
            return query.ToEntityArray(allocator);
        }

        internal static bool MatchesArchetype(EntityQuery query, Entity entity) => query.MatchesIgnoreFilter(entity);

        internal static EntityQuery CreateValueApply(EntityManager manager, ComponentType type)
        {
            var builder = new EntityQueryBuilder(Allocator.Temp);
            var types = new NativeList<ComponentType>(1, Allocator.Temp);
            try
            {
                types.Add(type);
                return builder.WithAll(ref types)
                    .WithOptions(EntityQueryOptions.IncludeDisabledEntities | EntityQueryOptions.IgnoreComponentEnabledState)
                    .Build(manager);
            }
            finally
            {
                types.Dispose();
                builder.Dispose();
            }
        }

        internal static bool HasValueApplyCandidates(EntityManager manager, ComponentType type)
        {
            using var query = CreateValueApply(manager, type);
            return !query.IsEmptyIgnoreFilter;
        }

        internal static EntityQuery Create(EntityManager entityManager,
            ref NativeList<ComponentType> present,
            ref NativeList<ComponentType> all,
            ref NativeList<ComponentType> any,
            ref NativeList<ComponentType> none,
            bool includeDisabledEntities = true,
            bool ignoreComponentEnabledState = false)
        {
            var builder = new EntityQueryBuilder(Allocator.Temp);
            try
            {
                if (present.Length != 0) builder.WithPresent(ref present);
                if (all.Length != 0) builder.WithAll(ref all);
                if (any.Length != 0) builder.WithAny(ref any);
                if (none.Length != 0) builder.WithNone(ref none);

                var options = EntityQueryOptions.Default;
                if (includeDisabledEntities) options |= EntityQueryOptions.IncludeDisabledEntities;
                if (ignoreComponentEnabledState) options |= EntityQueryOptions.IgnoreComponentEnabledState;
                builder.WithOptions(options);
                return builder.Build(entityManager);
            }
            finally
            {
                builder.Dispose();
            }
        }

        internal static ChunkSet GetChunks(EntityQuery query, Allocator allocator) =>
            new ChunkSet(query.ToArchetypeChunkArray(allocator));

        internal static int CountUnfilteredChunks(EntityQuery query) => query.CalculateChunkCountWithoutFiltering();

        internal static int CountMatchingEntities(EntityQuery query) => query.CalculateEntityCount();

        internal static int ResolveSingletonCandidate(EntityManager manager, EntityQuery query,
            ComponentType? targetPresenceCheck, out Entity entity)
        {
            entity = Entity.Null;
            int count = CountMatchingEntities(query);
            if (count == 0 || (count > 1 && !targetPresenceCheck.HasValue)) return count;

            using var matches = query.ToEntityArray(Allocator.Temp);
            int candidateCount = 0;
            foreach (var match in matches)
            {
                if (targetPresenceCheck.HasValue && !manager.HasComponent(match, targetPresenceCheck.Value)) continue;
                entity = match;
                candidateCount++;
            }
            if (candidateCount != 1) entity = Entity.Null;
            return candidateCount;
        }

        internal static int CountChunkEntities(ArchetypeChunk chunk) => chunk.Count;

        internal static bool TryCreateMatch(EntityManager manager, NativeList<ComponentType> all,
            NativeList<ComponentType> any, NativeList<ComponentType> none, out EntityQuery query,
            out bool requiresTargetPresenceCheck, ComponentType? requiredType = null)
        {
            query = default;
            requiresTargetPresenceCheck = false;
            using var allStorage = CopyDistinct(all);
            using var anyStorage = CopyDistinct(any);
            using var noneStorage = CopyDistinct(none);
            var required = allStorage;
            var alternatives = anyStorage;
            var excluded = noneStorage;

            foreach (var type in required)
                if (excluded.Contains(type)) return false;
            if (alternatives.Length != 0)
            {
                bool anyAlreadyRequired = false;
                foreach (var type in alternatives)
                    if (required.Contains(type)) anyAlreadyRequired = true;
                if (anyAlreadyRequired) alternatives.Clear();
                else
                {
                    for (int i = alternatives.Length - 1; i >= 0; i--)
                        if (excluded.Contains(alternatives[i])) alternatives.RemoveAtSwapBack(i);
                    if (alternatives.Length == 0) return false;
                }
            }

            using var builder = new EntityQueryBuilder(Allocator.Temp);
            if (requiredType is ComponentType target && !required.Contains(target))
            {
                using var targetStorage = new NativeList<ComponentType>(1, Allocator.Temp);
                var targetTypes = targetStorage;
                targetTypes.Add(target);
                int excludedIndex = excluded.IndexOf(target);
                if (excludedIndex >= 0)
                {
                    if (!target.TypeIndex.IsEnableable) return false;
                    excluded.RemoveAtSwapBack(excludedIndex);
                    builder.WithDisabled(ref targetTypes);
                }
                else if (alternatives.Contains(target))
                {
                    if (target.TypeIndex.IsEnableable && alternatives.Length > 1)
                    {
                        requiresTargetPresenceCheck = true;
                    }
                    else
                    {
                        required.Add(target);
                        alternatives.Clear();
                    }
                }
                else builder.WithPresent(ref targetTypes);
            }
            AddMatch(builder, ref required, ref alternatives, ref excluded);
            query = builder.Build(manager);
            return true;
        }

        private static NativeList<ComponentType> CopyDistinct(NativeList<ComponentType> source)
        {
            var result = new NativeList<ComponentType>(source.Length, Allocator.Temp);
            foreach (var type in source)
                if (!result.Contains(type)) result.Add(type);
            return result;
        }

        private static void AddMatch(EntityQueryBuilder builder, ref NativeList<ComponentType> all,
            ref NativeList<ComponentType> any, ref NativeList<ComponentType> none)
        {
            if (all.Length != 0) builder.WithAll(ref all);
            if (any.Length != 0) builder.WithAny(ref any);
            if (none.Length != 0) builder.WithNone(ref none);
            builder.WithOptions(EntityQueryOptions.IncludeDisabledEntities);
        }
    }
}
