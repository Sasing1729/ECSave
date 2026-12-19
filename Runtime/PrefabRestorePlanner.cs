using System.Collections.Generic;
using ECSave.Application.Apply;
using ECSave.Application.Pipeline;
using ECSave.Dod.Store;
using ECSave.Dod.Validation;
using Unity.Entities;

namespace ECSave
{
    internal sealed class PrefabRestorePlanner
    {
        private readonly HashSet<(Bytes16, ulong)> _existingPrefabs = new();
        private readonly Dictionary<(Bytes16, ulong), (Entity Prefab, Dictionary<ulong, int> Entries)> _prefabCreates = new();
        private readonly Dictionary<(Bytes16, ulong), List<ulong>> _prefabRemovals = new();

        internal readonly List<int> SceneCreates = new();
        internal readonly List<(StoredPersistentId Id, Entity Template, Bytes16 Source, ulong InstanceKey, ulong MemberKey)> Bindings = new();

        internal bool Include(in DeltaBaseline baseline, in MappingTable mapping, in SavedEntityRecord saved)
        {
            var location = baseline.Location;
            int entity = location.EntityIndex;
            if (baseline.Prefab != Entity.Null && mapping.RuntimeEntityOf[entity] != Entity.Null)
                _existingPrefabs.Add((location.Source, location.InstanceKey));
            if (baseline.Prefab != Entity.Null && saved.Exists == 0 &&
                mapping.State[entity] == MappingState.None)
            {
                var key = (location.Source, location.InstanceKey);
                if (!_prefabRemovals.TryGetValue(key, out var removedMembers))
                    _prefabRemovals.Add(key, removedMembers = new List<ulong>());
                removedMembers.Add(location.MemberKey);
            }
            if (saved.Exists == 0 || mapping.State[entity] is MappingState.Skipped or MappingState.OutOfRegion)
                return false;
            if (mapping.RuntimeEntityOf[entity] == Entity.Null)
            {
                if (baseline.Prefab == Entity.Null) SceneCreates.Add(entity);
                else
                {
                    var key = (location.Source, location.InstanceKey);
                    if (!_prefabCreates.TryGetValue(key, out var batch))
                        _prefabCreates.Add(key, batch = (baseline.Prefab, new Dictionary<ulong, int>()));
                    batch.Entries.Add(location.MemberKey, entity);
                }
            }
            if (baseline.Prefab != Entity.Null)
                Bindings.Add((saved.Id, baseline.Template, location.Source, location.InstanceKey, location.MemberKey));
            return true;
        }

        internal List<PrefabCreationRequest> BuildRequests()
        {
            var requests = new List<PrefabCreationRequest>();
            foreach (var batch in _prefabCreates)
            {
                if (_existingPrefabs.Contains(batch.Key)) throw new PipelineFailureException(StoredErrorCode.CompatibilityFailed);
                _prefabRemovals.TryGetValue(batch.Key, out var removedMembers);
                requests.Add(new PrefabCreationRequest(batch.Value.Prefab, batch.Value.Entries, removedMembers));
            }
            return requests;
        }
    }
}
