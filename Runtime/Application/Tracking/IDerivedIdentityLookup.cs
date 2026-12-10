using ECSave;
using Unity.Entities;

namespace ECSave.Application.Tracking
{
    internal interface IDerivedIdentityLookup
    {
        bool TryGetDerived(Entity entity, out StoredPersistentId id);
    }
}
