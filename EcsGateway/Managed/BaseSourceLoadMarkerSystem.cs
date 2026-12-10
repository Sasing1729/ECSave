using Unity.Entities;
using Unity.Scenes;

namespace ECSave.EcsGateway.Managed
{
    internal struct BaseSourceLoadMarker : IComponentData { }

    [WorldSystemFilter(WorldSystemFilterFlags.ProcessAfterLoad)]
    [UpdateInGroup(typeof(ProcessAfterLoadGroup))]
    internal partial class BaseSourceLoadMarkerSystem : SystemBase
    {
        protected override void OnUpdate() => EntityManager.CreateEntity(typeof(BaseSourceLoadMarker));
    }
}
