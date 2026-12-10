using Unity.Entities;

namespace ECSave.EcsGateway.Managed
{
    [DisableAutoCreation]
    internal partial class EcsSnapshotAccessSystem : SystemBase
    {
        internal static EcsSnapshotAccessSystem Get(World world) => world.GetOrCreateSystemManaged<EcsSnapshotAccessSystem>();

        protected override void OnUpdate() { }
    }
}
