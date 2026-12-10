using Unity.Entities;

namespace ECSave.EcsGateway.Unmanaged
{
    /// <summary>Read-only wrapper around Entities' storage lookup.</summary>
    internal readonly struct EntityExistsLookup
    {
        private readonly EntityStorageInfoLookup _lookup;

        internal EntityExistsLookup(EntityStorageInfoLookup lookup) { _lookup = lookup; }
        public bool Exists(Entity entity) => _lookup.Exists(entity);
    }
}
