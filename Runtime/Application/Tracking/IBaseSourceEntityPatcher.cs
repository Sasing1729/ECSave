using ECSave.Dod.Store;
using Unity.Collections;

namespace ECSave.Application.Tracking
{
    internal interface IBaseSourceEntityPatcher
    {
        void CreateEntities(in CreateEntitiesRequest request);
        NativeArray<RebindRecord> Rebind(in RebindRequest request, Allocator allocator);
        void UndoRebind(in NativeArray<RebindRecord> records);
    }
}
