using System;
using Unity.Entities;

namespace ECSave.EcsGateway.Unmanaged
{
    /// <summary>Untyped buffer resize and element access during an apply section.</summary>
    internal struct BufferWriteHandle
    {
        private readonly byte _valid;
        private DynamicComponentTypeHandle _typeHandle;
        internal bool IsValid => _valid == 1;

        private BufferWriteHandle(DynamicComponentTypeHandle typeHandle)
        {
            _valid = 1;
            _typeHandle = typeHandle;
        }

        internal static BufferWriteHandle Create(in ApplySection section,
            DynamicComponentTypeHandle typeHandle)
        {
            if (!section.IsValid)
                throw new InvalidOperationException("A buffer write handle requires an active apply section.");
            if (typeHandle.IsReadOnly)
                throw new InvalidOperationException("A buffer write handle requires a read/write type handle.");
            return new BufferWriteHandle(typeHandle);
        }

        internal void ResizeUninitialized(in ChunkView chunk, int row, int length) =>
            chunk.ResizeBufferUninitialized(ref _typeHandle, row, length);

        internal unsafe void* GetPointerAndLength(in ChunkView chunk, int row, out int length) =>
            chunk.GetBufferDataPtrRW(ref _typeHandle, row, out length);

        internal void SetEnabled(in ChunkView chunk, int row, bool enabled) =>
            chunk.SetEnabled(ref _typeHandle, row, enabled);
    }
}
