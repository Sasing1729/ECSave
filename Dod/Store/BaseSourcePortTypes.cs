using ECSave.Dod.Jobs;
using Unity.Collections;

namespace ECSave.Dod.Store
{
    // The frozen names and roles are fixed in WP-01. Fields are added by the listed integration WPs.
    internal struct SaveDeltaInput
    {
        internal SnapshotData Snapshot;
        internal NativeArray<PiStateRecord>.ReadOnly PiStates;
    }

    internal struct DeltaResult
    {
        internal SnapshotData Snapshot;
    }

    internal struct BaseSourceEncodeInput
    {
        internal bool RequireInstanceScopedSubScenes;
        internal EntityTable Table;
    }

    internal struct SectionBytes
    {
        internal NativeArray<byte> Bytes;
        internal SaveSectionRange Range;
    }
    internal struct SourceCheckInput { }
    internal struct SourceCheck { }
    internal struct MapDerivedInput { }
    internal struct PlanDeltaInput { }
    internal struct CreateEntitiesRequest { }
    internal struct RebindRequest { }
    internal struct RebindRecord { }
}
