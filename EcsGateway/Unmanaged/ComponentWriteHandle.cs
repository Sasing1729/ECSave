using System;
using Unity.Entities;

namespace ECSave.EcsGateway.Unmanaged
{
    /// <summary>Read/write access to one registered IComponentData type during an apply section.</summary>
    internal struct ComponentWriteHandle<T> where T : unmanaged, IComponentData
    {
        private readonly byte _valid;
        private ComponentTypeHandle<T> _typeHandle;
        internal bool IsValid => _valid == 1;

        private ComponentWriteHandle(ComponentTypeHandle<T> typeHandle)
        {
            _valid = 1;
            _typeHandle = typeHandle;
        }

        internal static ComponentWriteHandle<T> Create(in ApplySection section,
            ComponentTypeHandle<T> typeHandle)
        {
            if (!section.IsValid)
                throw new InvalidOperationException("A component write handle requires an active apply section.");
            if (typeHandle.IsReadOnly)
                throw new InvalidOperationException("A component write handle requires a read/write type handle.");
            return new ComponentWriteHandle<T>(typeHandle);
        }

        internal unsafe T* GetPointer(in ChunkView chunk) =>
            chunk.GetComponentDataPtrRW(ref _typeHandle);
    }
}
