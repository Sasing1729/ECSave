using Unity.Entities;
using ECSave.EcsGateway.Unmanaged;
using System;
using System.Collections.Generic;
using Unity.Collections;

namespace ECSave.EcsGateway.Managed
{
    internal static class EcsTypes
    {
        internal static int GetRuntimeTypeIndex(Type type) => TypeManager.GetTypeIndex(type).Value;

        internal static bool IsEnableableComponent(Type type) => typeof(IEnableableComponent).IsAssignableFrom(type);

        internal static int GetSnapshotValueAlignment(int typeIndex) =>
            Math.Max(1, TypeManager.GetTypeInfo(new TypeIndex { Value = typeIndex }).AlignmentInBytes);

        internal static string GetRuntimeTypeName(int typeIndex) =>
            GetRuntimeType(typeIndex).FullName;

        internal static Type GetRuntimeType(int typeIndex) => TypeManager.GetType(new TypeIndex { Value = typeIndex });

        internal static bool IsDiagnosticInfrastructureType(Type type) =>
            type == typeof(Entity) || type == typeof(Simulate) || type == typeof(ECSaveAlive) ||
            type == typeof(ECSaveTracked) || type == typeof(ECSaveSourceKey) || type == typeof(ECSaveSourceKeyMissing) ||
            type == typeof(BaseSourceLoadMarker);

        internal static DynamicSharedComponentTypeHandle GetSharedComponentReadHandle(EntityManager manager, int typeIndex) =>
            manager.GetDynamicSharedComponentTypeHandle(ReadOnlyComponent(typeIndex));

        internal static TypeAccess GetValueReadAccess(EntityManager manager, TypeKind kind, int typeIndex)
        {
            var index = new TypeIndex { Value = typeIndex };
            return new TypeAccess(kind, typeIndex, index.IsEnableable,
                manager.GetDynamicComponentTypeHandle(ComponentType.ReadOnly(index)));
        }

        internal static HashSet<int> GetPresentDiagnosticTypeIndices(EntityManager manager)
        {
            var result = new HashSet<int>();
            using var archetypes = new NativeList<EntityArchetype>(Allocator.Temp);
            manager.GetAllArchetypes(archetypes);
            foreach (var archetype in archetypes)
            {
                if (archetype.ChunkCount == 0) continue;
                using var types = archetype.GetComponentTypes();
                foreach (var component in types)
                {
                    var index = component.TypeIndex;
                    bool requiresManagedStorage = (index.Flags & TypeManager.ManagedComponentTypeFlag) != 0;
                    if (index.IsCleanupComponent || requiresManagedStorage || index.IsTemporaryBakingType || index.IsBakingOnlyType)
                        continue;
                    result.Add(index.Value);
                }
            }
            return result;
        }

        internal static TypeAccess GetTypeAccess(SystemBase system, TypeKind kind, int typeIndexValue)
        {
            var unityTypeIndex = new TypeIndex { Value = typeIndexValue };
            var componentHandle = default(DynamicComponentTypeHandle);
            var sharedHandle = default(DynamicSharedComponentTypeHandle);
            var componentType = ComponentType.ReadOnly(unityTypeIndex);

            if (kind == TypeKind.SharedComponent)
                sharedHandle = system.GetDynamicSharedComponentTypeHandle(componentType);
            else if (kind != TypeKind.ChunkComponent)
                componentHandle = system.GetDynamicComponentTypeHandle(componentType);

            return new TypeAccess(kind, typeIndexValue, unityTypeIndex.IsEnableable,
                componentHandle, sharedHandle);
        }

        internal static EntityExistsLookup GetEntityExistsLookup(SystemBase system) =>
            new EntityExistsLookup(system.GetEntityStorageInfoLookup());

        internal static EntityTypeHandle GetEntityTypeHandle(SystemBase system) =>
            system.GetEntityTypeHandle();

        internal static EntityTypeHandle GetEntityTypeHandle(EntityManager manager) =>
            manager.GetEntityTypeHandle();

        internal static ComponentTypeHandle<ECSaveTracked> GetTrackingMarkerHandle(EntityManager manager) =>
            manager.GetComponentTypeHandle<ECSaveTracked>(isReadOnly: true);

        internal static ComponentTypeHandle<ECSaveAlive> GetAliveTrackingMarkerHandle(EntityManager manager) =>
            manager.GetComponentTypeHandle<ECSaveAlive>(isReadOnly: true);

        internal static ComponentType ReadOnlyComponent(int typeIndex) =>
            ComponentType.ReadOnly(new TypeIndex { Value = typeIndex });

        internal static ComponentType ReadOnlyComponent(Type type) => ComponentType.ReadOnly(type);

        internal static int MaximumChunkCapacity => TypeManager.MaximumChunkCapacity;

        internal static ComponentType GetChunkComponentQueryType(int typeIndexValue)
        {
            var typeIndex = new TypeIndex { Value = typeIndexValue };
            if (typeIndex.IsChunkComponent)
                throw new ArgumentException("Expected the underlying component type index, not a chunk type index.",
                    nameof(typeIndexValue));
            return ComponentType.ReadOnly(TypeManager.MakeChunkComponentTypeIndex(typeIndex));
        }

        internal static ComponentTypeHandle<T> GetChunkComponentReadHandle<T>(EntityManager entityManager)
            where T : unmanaged, IComponentData => entityManager.GetComponentTypeHandle<T>(isReadOnly: true);

        internal static DynamicComponentTypeHandle GetChunkPresenceHandle(EntityManager manager, int typeIndex) =>
            manager.GetDynamicComponentTypeHandle(GetChunkComponentQueryType(typeIndex));

        internal static ComponentType GetLoadComponentType(TypeKind kind, int typeIndexValue)
        {
            var index = new TypeIndex { Value = typeIndexValue };
            if (index.IsChunkComponent || index.IsCleanupComponent)
                throw new ArgumentException("Expected a registered non-cleanup runtime type.", nameof(typeIndexValue));
            switch (kind)
            {
                case TypeKind.Component when !index.IsBuffer && !index.IsSharedComponentType:
                case TypeKind.Buffer when index.IsBuffer:
                case TypeKind.SharedComponent when index.IsSharedComponentType:
                    return ComponentType.ReadWrite(index);
                case TypeKind.ChunkComponent when !index.IsBuffer && !index.IsSharedComponentType:
                    return ComponentType.ReadWrite(TypeManager.MakeChunkComponentTypeIndex(index));
                default:
                    throw new ArgumentException("The registered kind does not match the runtime type.", nameof(kind));
            }
        }

        internal static ComponentWriteHandle<T> CreateComponentWriteHandle<T>(
            EntityManager entityManager, in ApplySection section, int registeredTypeIndex)
            where T : unmanaged, IComponentData
        {
            EnsureApplySection(in section);
            if (TypeManager.GetTypeIndex<T>().Value != registeredTypeIndex)
                throw new ArgumentException("The registered type index does not match the component type.",
                    nameof(registeredTypeIndex));
            return ComponentWriteHandle<T>.Create(section,
                entityManager.GetComponentTypeHandle<T>(isReadOnly: false));
        }

        internal static BufferWriteHandle CreateBufferWriteHandle(EntityManager entityManager,
            in ApplySection section, int registeredTypeIndex)
        {
            EnsureApplySection(in section);
            var typeIndex = new TypeIndex { Value = registeredTypeIndex };
            if (!typeIndex.IsBuffer)
                throw new ArgumentException("The registered type index is not a buffer type.",
                    nameof(registeredTypeIndex));
            var handle = entityManager.GetDynamicComponentTypeHandle(ComponentType.ReadWrite(typeIndex));
            return BufferWriteHandle.Create(section, handle);
        }

        internal static EnabledWriteHandle CreateEnabledWriteHandle(EntityManager entityManager,
            in ApplySection section, int registeredTypeIndex)
        {
            EnsureApplySection(in section);
            var typeIndex = new TypeIndex { Value = registeredTypeIndex };
            if (!typeIndex.IsEnableable)
                throw new ArgumentException("The registered type does not implement IEnableableComponent.",
                    nameof(registeredTypeIndex));
            var handle = entityManager.GetDynamicComponentTypeHandle(ComponentType.ReadWrite(typeIndex));
            return EnabledWriteHandle.Create(section, handle);
        }

        private static void EnsureApplySection(in ApplySection section)
        {
            if (!section.IsValid)
                throw new InvalidOperationException("Write handles can only be created inside an apply section.");
        }
    }
}
