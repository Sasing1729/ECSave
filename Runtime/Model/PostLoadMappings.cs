using System.Collections.Generic;
using Unity.Entities;

namespace ECSave
{
    /// <summary>Entity mappings from one successful Load.</summary>
    public sealed class PostLoadMappings
    {
        private readonly Dictionary<StoredPersistentId, Entity> _persistent;
        private readonly Dictionary<uint, Entity> _logical;

        internal PostLoadMappings(Dictionary<StoredPersistentId, Entity> persistent, Dictionary<uint, Entity> logical, int count)
        {
            _persistent = persistent;
            _logical = logical;
            Count = count;
        }

        public int Count { get; }

        public bool TryGetEntity(PersistentId persistentId, out Entity entity) => _persistent.TryGetValue(persistentId.StoredValue, out entity);

        public bool TryGetEntityByLogicalId(uint logicalEntityId, out Entity entity) => _logical.TryGetValue(logicalEntityId, out entity);
    }
}
