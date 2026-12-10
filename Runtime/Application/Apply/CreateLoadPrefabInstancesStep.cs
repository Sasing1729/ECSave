using System;
using System.Collections.Generic;
using ECSave.Application.Diagnostics;
using ECSave.Application.Execution;
using ECSave.Dod.Store;
using ECSave.EcsGateway.Managed;
using Unity.Collections;
using Unity.Entities;

namespace ECSave.Application.Apply
{
    internal readonly struct PrefabCreationRequest
    {
        internal readonly Entity Prefab;
        internal readonly IReadOnlyDictionary<ulong, int> EntryByMember;
        internal readonly IReadOnlyCollection<ulong> RemovedMembers;

        internal PrefabCreationRequest(Entity prefab, IReadOnlyDictionary<ulong, int> entryByMember,
            IReadOnlyCollection<ulong> removedMembers = null)
        {
            Prefab = prefab;
            EntryByMember = entryByMember;
            RemovedMembers = removedMembers;
        }
    }

    internal sealed class CreateLoadPrefabInstancesStep : IApplyStep
    {
        private readonly NativeArray<PlanEntry> _entries;
        private readonly IReadOnlyList<PrefabCreationRequest> _requests;
        private readonly NativeArray<Entity> _roots;
        private readonly NativeList<PrefabMemberMatch> _matches;
        private readonly IReadOnlyList<int> _sceneEntries;
        private readonly NativeArray<Entity> _sceneMembers;

        internal CreateLoadPrefabInstancesStep(in ApplyPlan plan, IReadOnlyList<PrefabCreationRequest> requests, BufferScope buffers,
            IReadOnlyList<int> sceneEntries = null)
        {
            _entries = plan.Entries;
            _requests = requests;
            _roots = buffers.AllocateArray<Entity>(requests.Count);
            _matches = buffers.AllocateList<PrefabMemberMatch>();
            _sceneEntries = sceneEntries ?? Array.Empty<int>();
            _sceneMembers = buffers.AllocateArray<Entity>(_sceneEntries.Count);
            var claimed = new HashSet<int>();
            foreach (var request in requests)
            {
                if (request.Prefab == Entity.Null || request.EntryByMember.Count == 0)
                    throw new ArgumentException("A Prefab creation request needs a Prefab and a saved member.", nameof(requests));
                foreach (int index in request.EntryByMember.Values)
                {
                    if ((uint)index >= (uint)_entries.Length || !claimed.Add(index))
                        throw new ArgumentException("A Prefab creation target must be a unique plan entry.", nameof(requests));
                    var entry = _entries[index];
                    if (entry.Action != PlanAction.Create || entry.BaseSlot < 0 || entry.Target != Entity.Null)
                        throw new ArgumentException("A Prefab member must target a new Base Source entity.", nameof(requests));
                }
            }
        }

        public StepResult Apply(ApplyContext context)
        {
            var entries = _entries;
            var roots = _roots;
            if (_sceneMembers.Length != 0)
            {
                EcsStructural.CreateEntities(context.Manager,
                    EcsStructural.CreateLoadArchetype(context.Manager, Array.Empty<ComponentType>()), _sceneMembers);
                for (int index = 0; index < _sceneEntries.Count; index++)
                {
                    int position = _sceneEntries[index];
                    var entry = entries[position];
                    entry.Target = _sceneMembers[index];
                    entries[position] = entry;
                }
            }
            for (int index = 0; index < _requests.Count; index++)
            {
                var request = _requests[index];
                var root = EcsStructural.InstantiateLoadPrefab(context.Manager, in context.Section, request.Prefab);
                roots[index] = root;
                var error = PrefabMemberMatching.Match(context.Manager, request.Prefab, root, _matches, out _);
                if (error != PrefabMemberError.None)
                    return Fail(context.Diagnostics, $"The cloned Prefab members could not be matched ({error}).");
                int matched = 0;
                foreach (var member in _matches)
                {
                    if (!request.EntryByMember.TryGetValue(member.Key, out int entryIndex)) continue;
                    var entry = entries[entryIndex];
                    entry.Target = member.Instance;
                    entries[entryIndex] = entry;
                    matched++;
                }
                if (matched != request.EntryByMember.Count)
                    return Fail(context.Diagnostics, "A saved member is missing from the cloned Prefab.");
                if (request.RemovedMembers != null)
                    foreach (ulong removed in request.RemovedMembers)
                        foreach (var member in _matches)
                            if (member.Key == removed)
                            {
                                EcsStructural.RemoveCreatedPrefabMember(context.Manager, in context.Section, root, member.Instance);
                                break;
                            }
            }
            return StepResult.Success;
        }

        public void Undo(ApplyContext context)
        {
            var entries = _entries;
            var roots = _roots;
            for (int index = _requests.Count - 1; index >= 0; index--)
            {
                if (roots[index] == Entity.Null) continue;
                EcsStructural.DestroyCreatedLoadEntity(context.Manager, roots[index]);
                roots[index] = Entity.Null;
                foreach (int entryIndex in _requests[index].EntryByMember.Values)
                {
                    var entry = entries[entryIndex];
                    entry.Target = Entity.Null;
                    entries[entryIndex] = entry;
                }
            }
            for (int index = _sceneEntries.Count - 1; index >= 0; index--)
            {
                var member = _sceneMembers[index];
                if (member == Entity.Null) continue;
                EcsStructural.DestroyCreatedLoadEntity(context.Manager, member);
                int position = _sceneEntries[index];
                var entry = entries[position];
                entry.Target = Entity.Null;
                entries[position] = entry;
            }
        }

        private static StepResult Fail(IDiagnosticsSink diagnostics, string message)
        {
            diagnostics.AddDiagnostic(new DiagnosticItem(DiagnosticCode.Other, message, null, DiagnosticTarget.ForSection("A1")));
            return StepResult.Failed(FailureKind.ApplyFailed, StoredErrorCode.ApplyError);
        }
    }
}
