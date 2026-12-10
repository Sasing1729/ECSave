using System.Collections.Generic;
using ECSave.Application.Execution;
using ECSave.Dod.Store;
using Unity.Collections;
using Unity.Entities;

namespace ECSave.Application.Tracking
{
    internal sealed class AutoPiBindings
    {
        private PiSlotSnapshot _snapshot;
        private readonly BufferScope _slots;
        private Dictionary<StoredPersistentId, PiStateRecord> _bindings;

        internal AutoPiBindings(PiStateManager state, BufferScope buffers)
        {
            _slots = buffers.Own(new BufferScope());
            _snapshot = state.CaptureSlots(_slots);
        }

        internal void IndexRecords()
        {
            if (_bindings != null) return;
            _bindings = _snapshot.BuildIndex(liveAutoOnly: true);
            _snapshot = default;
            _slots.Dispose();
        }

        internal bool Matches(in PiStateRecord current)
        {
            IndexRecords();
            return _bindings.TryGetValue(current.Id, out var original) && current.Entity == original.Entity &&
                current.Slot == original.Slot && current.Generation == original.Generation;
        }
    }

    internal readonly struct PiSlotSnapshot
    {
        private readonly NativeArray<StoredPersistentId>.ReadOnly _ids;
        private readonly NativeArray<Entity>.ReadOnly _entities;
        private readonly NativeArray<uint>.ReadOnly _generations;
        private readonly NativeArray<byte>.ReadOnly _flags;
        internal PiSlotSnapshot(NativeArray<StoredPersistentId>.ReadOnly ids, NativeArray<Entity>.ReadOnly entities,
            NativeArray<uint>.ReadOnly generations, NativeArray<byte>.ReadOnly flags)
        {
            _ids = ids;
            _entities = entities;
            _generations = generations;
            _flags = flags;
        }

        internal bool IsCreated => _ids.IsCreated;

        internal Dictionary<StoredPersistentId, PiStateRecord> BuildIndex(bool liveAutoOnly)
        {
            var bindings = new Dictionary<StoredPersistentId, PiStateRecord>();
            for (int slot = 0; slot < _ids.Length; slot++)
            {
                var id = _ids[slot];
                byte flags = _flags[slot];
                if (!id.IsValid || (liveAutoOnly && (id.Kind != StoredPersistentIdKind.AutoAssigned || (flags & PiFlags.Exists) == 0))) continue;
                bindings.Add(id, new PiStateRecord(id, _entities[slot], slot, _generations[slot], flags));
            }
            return bindings;
        }
    }
}
