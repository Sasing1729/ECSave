using Unity.Entities;

namespace ECSave.EcsGateway.Unmanaged
{
    internal struct ECSaveSourceKey : IComponentData
    {
        internal ulong Value;
    }

    internal struct ECSaveSourceKeyMissing : IComponentData { }
}
