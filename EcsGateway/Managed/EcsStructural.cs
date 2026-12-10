using System;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using ECSave.EcsGateway.Unmanaged;

namespace ECSave.EcsGateway.Managed
{
    /// <summary>Centralizes main-thread structural changes and explicit job synchronization.</summary>
    internal static class EcsStructural
    {
        internal static void CompleteAllJobs(EntityManager entityManager) =>
            entityManager.CompleteAllTrackedJobs();

        /// <summary>Completes World jobs before the multi-pass snapshot capture begins.</summary>
        internal static void CompleteForSnapshot(EntityManager entityManager) =>
            entityManager.CompleteAllTrackedJobs();

        internal static int GetEntityOrderVersion(EntityManager entityManager) => entityManager.EntityOrderVersion;

        internal static T GetSharedSnapshotValue<T>(EntityManager manager, int sharedIndex)
            where T : unmanaged, ISharedComponentData => manager.GetSharedComponent<T>(sharedIndex);

        internal static ApplySection BeginApplySection(EntityManager entityManager)
        {
            entityManager.CompleteAllTrackedJobs();
            return ApplySection.Issue();
        }

        internal static void CreateEntities(EntityManager entityManager,
            EntityArchetype archetype, NativeArray<Entity> entities) =>
            entityManager.CreateEntity(archetype, entities);

        internal static EntityArchetype CreateLoadArchetype(EntityManager manager, ComponentType[] types) =>
            manager.CreateArchetype(types);

        internal static bool HasLoadType(EntityManager manager, Entity entity, ComponentType type) =>
            manager.HasComponent(entity, type);

        internal static DynamicSharedComponentTypeHandle GetSharedLoadHandle(EntityManager manager, ComponentType type) =>
            manager.GetDynamicSharedComponentTypeHandle(type);

        internal static int GetSharedLoadIndex(ArchetypeChunk chunk, ref DynamicSharedComponentTypeHandle handle) =>
            chunk.GetSharedComponentIndex(ref handle);

        internal static unsafe void CopySharedLoadValue(ArchetypeChunk chunk, ComponentType type,
            ref DynamicSharedComponentTypeHandle handle, NativeArray<byte> values, int offset, int size)
        {
            if (TypeManager.GetTypeInfo(type.TypeIndex).TypeSize != size || offset < 0 || size > values.Length - offset)
                throw new ArgumentException("The SharedComponent backup layout or range is invalid.", nameof(values));
            var value = chunk.GetDynamicSharedComponentDataAddress(ref handle);
            if (value == null) throw new InvalidOperationException("The SharedComponent backup value is unavailable.");
            UnsafeUtility.MemCpy((byte*)NativeArrayUnsafeUtility.GetUnsafePtr(values) + offset, value, size);
        }

        internal static bool AddLoadType(EntityManager manager, Entity entity, ComponentType type) =>
            manager.AddComponent(entity, type);

        internal static bool RemoveLoadType(EntityManager manager, Entity entity, ComponentType type) =>
            manager.RemoveComponent(entity, type);

        internal static void AddComponent(EntityManager entityManager,
            NativeArray<Entity> entities, ComponentType componentType) =>
            entityManager.AddComponent(entities, componentType);

        internal static void RemoveComponent(EntityManager entityManager,
            NativeArray<Entity> entities, ComponentType componentType) =>
            entityManager.RemoveComponent(entities, componentType);

        internal static void DestroyEntities(EntityManager entityManager,
            NativeArray<Entity> entities) =>
            entityManager.DestroyEntity(entities);

        internal static NativeArray<Entity> GetLinkedDeletionMembers(EntityManager manager, Entity root)
        {
            if (!manager.HasBuffer<LinkedEntityGroup>(root)) return default;
            var group = manager.GetBuffer<LinkedEntityGroup>(root, true).Reinterpret<Entity>().AsNativeArray();
            // Unity reserves the first row for the root and cascades through the remaining rows.
            return group.Length <= 1 ? default : group.GetSubArray(1, group.Length - 1);
        }

        internal static void DeleteLoadTargets(EntityManager manager, in ApplySection section,
            NativeArray<Entity> targets, NativeArray<Entity> scratch)
        {
            RequireApplySection(in section);
            int count = 0;
            foreach (var entity in targets)
                if (manager.HasComponent<ECSaveTracked>(entity)) scratch[count++] = entity;
            if (count != 0) manager.RemoveComponent(scratch.GetSubArray(0, count), ComponentType.ReadWrite<ECSaveTracked>());

            count = 0;
            foreach (var entity in targets)
                if (manager.Exists(entity)) scratch[count++] = entity;
            if (count != 0) DestroyEntities(manager, scratch.GetSubArray(0, count));
        }

        internal static void DestroyCreatedLoadEntity(EntityManager manager, Entity entity) =>
            manager.DestroyEntity(entity);

        internal static Entity InstantiateLoadPrefab(EntityManager manager, in ApplySection section, Entity prefab)
        {
            RequireApplySection(in section);
            return manager.Instantiate(prefab);
        }

        internal static void RemoveCreatedPrefabMember(EntityManager manager, in ApplySection section, Entity root, Entity member)
        {
            RequireApplySection(in section);
            if (root == member || !manager.HasBuffer<LinkedEntityGroup>(root) ||
                GetLinkedDeletionMembers(manager, member).Length != 0)
                throw new InvalidOperationException("The deleted member does not belong to a flat cloned Prefab group.");
            var group = manager.GetBuffer<LinkedEntityGroup>(root);
            for (int index = 1; index < group.Length; index++)
            {
                if (group[index].Value != member) continue;
                group.RemoveAt(index);
                manager.DestroyEntity(member);
                return;
            }
            throw new InvalidOperationException("The deleted member is missing from the cloned Prefab group.");
        }

        internal static void SetSharedValue<T>(EntityManager entityManager, in ApplySection section,
            NativeArray<Entity> targets, in T value) where T : unmanaged, ISharedComponentData
        {
            RequireApplySection(in section);
            var type = ComponentType.ReadWrite<T>();
            foreach (var entity in targets)
                if (!entityManager.HasComponent(entity, type))
                    throw new InvalidOperationException("An apply target lacks the required SharedComponent.");
            if (targets.Length != 0) entityManager.SetSharedComponent(targets, value);
        }

        internal static void SetChunkValue<T>(EntityManager entityManager, in ApplySection section,
            ArchetypeChunk chunk, in T value) where T : unmanaged, IComponentData
        {
            RequireApplySection(in section);
            entityManager.SetChunkComponentData(chunk, value);
        }

        internal static bool IsZeroSizeChunkValue<T>() where T : unmanaged, IComponentData =>
            TypeManager.GetTypeInfo<T>().IsZeroSized;

        internal static T GetChunkValue<T>(EntityManager manager, ArchetypeChunk chunk)
            where T : unmanaged, IComponentData
        {
            RequireLoadChunkType<T>(chunk);
            var handle = EcsTypes.GetChunkComponentReadHandle<T>(manager);
            return chunk.GetChunkComponentData(ref handle);
        }

        internal static void RequireLoadChunkType<T>(ArchetypeChunk chunk) where T : unmanaged, IComponentData
        {
            if (chunk == ArchetypeChunk.Null || !chunk.HasChunkComponent<T>())
                throw new ArgumentException("The target chunk does not contain the requested Chunk Component.", nameof(chunk));
        }

        internal static ArchetypeChunk GetApplyChunk(EntityManager manager, Entity entity) =>
            manager.GetChunk(entity);

        internal static bool IsSameChunk(ArchetypeChunk first, ArchetypeChunk second) => first.Equals(second);

        internal static bool EntityExists(EntityManager manager, Entity entity) =>
            manager.Exists(entity);

        internal static bool TryGetLiveTrackingMarker(EntityManager manager, Entity entity, out ECSaveTracked marker)
        {
            marker = default;
            if (!manager.HasComponent<ECSaveAlive>(entity) || !manager.HasComponent<ECSaveTracked>(entity)) return false;
            marker = manager.GetComponentData<ECSaveTracked>(entity);
            return true;
        }

        internal static void SetTrackingMarker(EntityManager manager, in ApplySection section, Entity entity, int slot, uint generation)
        {
            RequireApplySection(in section);
            manager.SetComponentData(entity, new ECSaveTracked { Slot = slot, Generation = generation });
        }

        internal static bool HasAliveMarker(EntityManager manager, Entity entity) => manager.HasComponent<ECSaveAlive>(entity);

        internal static void AddTrackingMarkers(EntityManager manager, NativeArray<Entity> entities)
        {
            var markers = new ComponentTypeSet(ComponentType.ReadWrite<ECSaveAlive>(), ComponentType.ReadWrite<ECSaveTracked>());
            manager.AddComponent(entities, in markers);
        }

        internal static void WriteTrackingMarker(EntityManager manager, Entity entity, in ECSaveTracked marker) =>
            manager.SetComponentData(entity, marker);

        internal static void RemoveTrackingMarkers(EntityManager manager, NativeArray<Entity> entities) =>
            manager.RemoveComponent(entities, ComponentType.ReadWrite<ECSaveTracked>());

        internal static void RemoveTrackingEnrollment(EntityManager manager, NativeArray<Entity> entities)
        {
            var markers = new ComponentTypeSet(ComponentType.ReadWrite<ECSaveAlive>(), ComponentType.ReadWrite<ECSaveTracked>());
            manager.RemoveComponent(entities, in markers);
        }

        internal static void ClearWorldTrackingMarkers(EntityManager manager)
        {
            var markers = new ComponentTypeSet(ComponentType.ReadWrite<ECSaveAlive>(), ComponentType.ReadWrite<ECSaveTracked>());
            using var builder = new EntityQueryBuilder(Allocator.Temp);
            using var query = builder.WithAny<ECSaveAlive, ECSaveTracked>()
                .WithOptions(EntityQueryOptions.IncludeDisabledEntities | EntityQueryOptions.IncludePrefab).Build(manager);
            manager.RemoveComponent(query, in markers);
        }

        internal static bool IsLoadMappingTarget(EntityManager manager, EntityQuery query, Entity entity) =>
            IsLiveLoadTarget(manager, entity) && query.MatchesIgnoreFilter(entity);

        internal static bool IsLiveLoadTarget(EntityManager manager, Entity entity) =>
            manager.Exists(entity) &&
            (!manager.HasComponent<ECSaveTracked>(entity) || manager.HasComponent<ECSaveAlive>(entity));

        internal static bool TryGetTrackingMarker(EntityManager manager, Entity entity, out ECSaveTracked marker)
        {
            bool exists = manager.HasComponent<ECSaveTracked>(entity);
            marker = exists ? manager.GetComponentData<ECSaveTracked>(entity) : default;
            return exists;
        }

        internal static void EnsureTrackingMarkers(EntityManager manager, in ApplySection section, Entity entity, int slot, uint generation)
        {
            RequireApplySection(in section);
            if (!manager.HasComponent<ECSaveAlive>(entity)) manager.AddComponent<ECSaveAlive>(entity);
            if (!manager.HasComponent<ECSaveTracked>(entity)) manager.AddComponent<ECSaveTracked>(entity);
            SetTrackingMarker(manager, in section, entity, slot, generation);
        }

        internal static void RestoreTrackingMarkers(EntityManager manager, in ApplySection section, Entity entity,
            bool hadAlive, bool hadTracked, ECSaveTracked marker)
        {
            RequireApplySection(in section);
            if (hadTracked) SetTrackingMarker(manager, in section, entity, marker.Slot, marker.Generation);
            else if (manager.HasComponent<ECSaveTracked>(entity)) manager.RemoveComponent<ECSaveTracked>(entity);
            if (!hadAlive && manager.HasComponent<ECSaveAlive>(entity)) manager.RemoveComponent<ECSaveAlive>(entity);
        }

        internal static NativeArray<Entity> GetApplyChunkMembers(EntityManager manager, ArchetypeChunk chunk) =>
            chunk.GetNativeArray(manager.GetEntityTypeHandle());

        internal static bool HasChunkType(ArchetypeChunk chunk, ref DynamicComponentTypeHandle handle) =>
            chunk.Has(ref handle);

        private static void RequireApplySection(in ApplySection section)
        {
            if (!section.IsValid)
                throw new InvalidOperationException("An apply section is required.");
        }
    }
}
