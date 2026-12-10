using Unity.Entities;

namespace ECSave.EcsGateway.Managed
{
    internal static class EcsWorld
    {
        internal static bool IsCreated(World world) => world.IsCreated;

        internal static ulong GetSequenceNumber(World world) => world.SequenceNumber;

        internal static EntityManager GetEntityManager(World world) => world.EntityManager;
    }
}
