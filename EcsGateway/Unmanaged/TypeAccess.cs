using Unity.Entities;
using Unity.Collections.LowLevel.Unsafe;

namespace ECSave.EcsGateway.Unmanaged
{
    /// <summary>Cached type handles for raw read access inside a chunk processor.</summary>
    internal struct TypeAccess
    {
        public TypeKind Kind;
        public int TypeIndex;
        public bool IsEnableable;
        public DynamicComponentTypeHandle ComponentHandle;
        // Non-shared access kinds keep this optional handle default. The snapshot path
        // completes tracked jobs before scheduling and only dereferences it for SharedComponent.
        [NativeDisableContainerSafetyRestriction]
        public DynamicSharedComponentTypeHandle SharedComponentHandle;

        internal TypeAccess(TypeKind kind, int typeIndex, bool isEnableable,
            DynamicComponentTypeHandle componentHandle,
            DynamicSharedComponentTypeHandle sharedComponentHandle = default)
        {
            Kind = kind;
            TypeIndex = typeIndex;
            IsEnableable = isEnableable;
            ComponentHandle = componentHandle;
            SharedComponentHandle = sharedComponentHandle;
        }
    }
}
