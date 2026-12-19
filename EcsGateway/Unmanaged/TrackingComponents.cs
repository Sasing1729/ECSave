using Unity.Entities;

namespace ECSave.EcsGateway.Unmanaged
{
    /// <summary>Present while an ECSave tracked Entity is alive.</summary>
    internal struct ECSaveAlive : IComponentData { }

    /// <summary>Cleanup marker carrying the persistent identity slot and its reuse generation.</summary>
    internal struct ECSaveTracked : ICleanupComponentData
    {
        public int Slot;
        public uint Generation;
    }
}
