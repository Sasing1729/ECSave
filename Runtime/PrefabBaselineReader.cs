using System.Collections.Generic;
using ECSave.Application.BaseSource;
using ECSave.Application.Execution;
using ECSave.Application.Pipeline;
using ECSave.Dod.Store;
using ECSave.EcsGateway.Managed;
using Unity.Collections;
using Unity.Entities;

namespace ECSave
{
    internal sealed class PrefabBaselineReader
    {
        private readonly SaveSystemLifetime _lifetime;
        private readonly EntityManager _manager;
        private readonly BufferScope _buffers;
        private readonly Dictionary<Bytes16, (Entity Root, RecordedBaseState Snapshot)> _prefabs = new();
        private readonly HashSet<BaseStateSectionKey> _prefabSections = new();

        internal PrefabBaselineReader(SaveSystemLifetime lifetime, EntityManager manager, BufferScope buffers)
        {
            _lifetime = lifetime;
            _manager = manager;
            _buffers = buffers;
        }

        internal List<BaseStateSectionKey> ObservedSections() => new List<BaseStateSectionKey>(_prefabSections);

        internal (Entity Root, RecordedBaseState Snapshot) ResolvePrefab(Bytes16 source)
        {
            if (_prefabs.TryGetValue(source, out var cached)) return cached;
            Entity chosen = Entity.Null;
            RecordedBaseState baseline = default;
            BaseStateSectionKey chosenSection = default;
            Bytes16? referenceHash = null;
            var recorder = _lifetime.BaseState;
            foreach (Entity root in recorder.FindPrefabRoots(source))
            {
                if (!recorder.TryGetRecordedPrefabSection(root, out var section))
                    throw new PipelineFailureException(StoredErrorCode.BaseSourceMissing);
                var candidate = CopyPrefab(root);
                if (chosen != Entity.Null)
                {
                    referenceHash ??= HashPrefab(source, in baseline);
                    var hash = HashPrefab(source, in candidate);
                    if (!referenceHash.HasValue || hash != referenceHash)
                        throw new PipelineFailureException(StoredErrorCode.BaseSourceMissing);
                    if (section.InstanceKey >= chosenSection.InstanceKey) continue;
                }
                chosen = root;
                chosenSection = section;
                baseline = candidate;
            }
            if (chosen == Entity.Null) throw new PipelineFailureException(StoredErrorCode.BaseSourceMissing);
            var result = (chosen, baseline);
            _prefabs.Add(source, result);
            return result;
        }

        private RecordedBaseState CopyPrefab(Entity root)
        {
            var group = EcsStructural.GetLinkedDeletionMembers(_manager, root);
            var members = _buffers.AllocateList<BaseSourceMember>(checked(group.Length + 1));
            var values = _buffers.AllocateList<RecordedBaseValue>();
            var bytes = _buffers.AllocateList<byte>();
            var keys = new HashSet<ulong>();
            AppendPrefabMember(root, members, values, bytes, keys);
            foreach (Entity entity in group) AppendPrefabMember(entity, members, values, bytes, keys);
            return new RecordedBaseState(members.AsArray().AsReadOnly(), values.AsArray().AsReadOnly(), bytes.AsArray().AsReadOnly());
        }

        private void AppendPrefabMember(Entity entity, NativeList<BaseSourceMember> members, NativeList<RecordedBaseValue> values,
            NativeList<byte> bytes, HashSet<ulong> keys)
        {
            var recorder = _lifetime.BaseState;
            if (!recorder.TryGetRecordedPrefabSection(entity, out var key) || !recorder.TryGet(key, out var baseline))
                throw new PipelineFailureException(StoredErrorCode.BaseSourceMissing);
            _prefabSections.Add(key);
            foreach (var member in baseline.Members)
            {
                if (member.Entity != entity) continue;
                if (!keys.Add(member.Key)) throw new PipelineFailureException(StoredErrorCode.BaseSourceMissing);
                members.Add(member);
                foreach (var value in baseline.Values)
                {
                    if (value.EntityKey != member.Key) continue;
                    int start = bytes.Length;
                    bytes.ResizeUninitialized(checked(start + value.Length));
                    NativeArray<byte>.Copy(baseline.Bytes, value.Offset, bytes.AsArray(), start, value.Length);
                    values.Add(new RecordedBaseValue(value.EntityKey, value.TypeKey, value.ElementCount,
                        value.EnableState, start, value.Length));
                }
                return;
            }
            throw new PipelineFailureException(StoredErrorCode.BaseSourceMissing);
        }

        private Bytes16? HashPrefab(Bytes16 source, in RecordedBaseState snapshot)
        {
            var localKeys = new Dictionary<Entity, ulong>();
            foreach (var member in snapshot.Members) localKeys.Add(member.Entity, member.Key);
            var registry = _lifetime.Registry.View;
            return BaseStateCanonicalHasher.Compute(0, in snapshot, in registry, _lifetime.Registry.Schedulers, entity =>
            {
                if (localKeys.TryGetValue(entity, out ulong key))
                    return new BaseStateReference { Kind = BaseStateReferenceKind.Source, SourceKind = 1, Source = source, EntityKey = key };
                if (_lifetime.BaseState.TryGetStableReference(entity, out var reference)) return reference;
                return _lifetime.Tracking.TryGetPersistentId(entity, out var id)
                    ? new BaseStateReference { Kind = BaseStateReferenceKind.PersistentId, PersistentId = id } : default;
            });
        }

    }
}
