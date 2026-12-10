using ECSave.Dod.Store;
using ECSave.EcsGateway.Managed;
using Unity.Entities;

namespace ECSave.Application.Tracking
{
    internal static class TrackingCollectionPolicy
    {
        internal static bool ShouldCollect(EntityManager manager, Entity entity, in CompiledRegistryView registry)
        {
            bool hasCollectingType = false;
            foreach (var type in registry.Types)
            {
                var component = EcsTypes.GetLoadComponentType(type.Kind, type.TypeIndex);
                if (!EcsStructural.HasLoadType(manager, entity, component)) continue;
                if ((type.Flags & TypeFlags.CollectOnDestroy) == 0) return false;
                hasCollectingType = true;
            }
            return hasCollectingType;
        }
    }
}
