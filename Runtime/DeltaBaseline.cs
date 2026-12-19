using ECSave.Application.BaseSource;
using ECSave.Dod.Validation;
using Unity.Entities;

namespace ECSave
{
    internal readonly struct DeltaBaseline
    {
        internal readonly SavedDeltaLocation Location;
        internal readonly RecordedBaseState Snapshot;
        internal readonly Entity Target, Prefab, Template;

        internal DeltaBaseline(SavedDeltaLocation location, RecordedBaseState snapshot, Entity target, Entity prefab, Entity template)
        {
            Location = location;
            Snapshot = snapshot;
            Target = target;
            Prefab = prefab;
            Template = template;
        }
    }
}
