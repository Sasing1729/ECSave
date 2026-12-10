using System;
using Unity.Entities;

namespace ECSave.EcsGateway.Unmanaged
{
    /// <summary>Dynamic enableable-state writes during an apply section.</summary>
    internal struct EnabledWriteHandle
    {
        private readonly byte _valid;
        private DynamicComponentTypeHandle _typeHandle;
        internal bool IsValid => _valid == 1;

        private EnabledWriteHandle(DynamicComponentTypeHandle typeHandle)
        {
            _valid = 1;
            _typeHandle = typeHandle;
        }

        internal static EnabledWriteHandle Create(in ApplySection section,
            DynamicComponentTypeHandle typeHandle)
        {
            if (!section.IsValid)
                throw new InvalidOperationException("An enabled-state write handle requires an active apply section.");
            if (typeHandle.IsReadOnly)
                throw new InvalidOperationException("An enabled-state write handle requires a read/write type handle.");
            return new EnabledWriteHandle(typeHandle);
        }

        internal void SetEnabled(in ChunkView chunk, int row, bool enabled) =>
            chunk.SetEnabled(ref _typeHandle, row, enabled);
    }
}
