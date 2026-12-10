using System;
using System.Collections.Generic;
using ECSave.Application.Apply;
using ECSave.Application.BaseSource;
using ECSave.Application.Execution;
using ECSave.Application.Load;
using ECSave.Application.Pipeline;
using ECSave.Application.Registry;
using ECSave.Codec;
using ECSave.Codec.Format;
using ECSave.Codec.Store;
using ECSave.Dod.Store;
using ECSave.Dod.Validation;
using ECSave.EcsGateway.Managed;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;

namespace ECSave
{
    internal sealed unsafe class LoadBaseSourceIntegration : ILoadDeltaPlanner
    {
        private readonly SaveSystemLifetime _lifetime;
        private readonly BaseSourceResolver _resolver;
        private readonly BufferScope _buffers;
        private readonly LockSchemaLayouts _history;
        private readonly EntityManager _manager;
        private readonly RestoreRegion _region;
        private NativeArray<SavedEntityRecord>.ReadOnly _entities;
        private NativeArray<int> _slots;
        private readonly List<Baseline> _baselines = new();
        private readonly HashSet<int> _skipped = new();
        private readonly Dictionary<Bytes16, (Entity Root, RecordedBaseState Snapshot)> _prefabs = new();
        private readonly HashSet<BaseStateSectionKey> _prefabSections = new();
        private SaveDataView _data;

        internal LoadBaseSourceIntegration(SaveSystemLifetime lifetime, BaseSourceResolver resolver, BufferScope buffers,
            EntityManager manager, LockSchemaLayouts history, RestoreRegion region)
        {
            _lifetime = lifetime;
            _resolver = resolver;
            _buffers = buffers;
            _history = history;
            _manager = manager;
            _region = region;
        }

        public void Read(in SaveDataView data, NativeArray<SavedEntityRecord>.ReadOnly entities)
        {
            _data = data;
            _entities = entities;
            _slots = _buffers.AllocateArray<int>(entities.Length);
            for (int index = 0; index < _slots.Length; index++) _slots[index] = -1;
            foreach (var section in data.Sections)
            {
                if (section.Kind != (ushort)SectionKind.BaseSource) continue;
                var deltas = _buffers.AllocateArray<SavedDeltaLocation>(checked((int)section.DeltaCount));
                if (!BaseSourceDeltaReader.TryRead(in data, entities, deltas))
                    throw new PipelineFailureException(StoredErrorCode.SectionMalformed);
                foreach (var location in deltas) Read(in location);
                break;
            }
        }

        private void Read(in SavedDeltaLocation location)
        {
            var entity = _entities[location.EntityIndex];
            Entity target = Entity.Null;
            Entity prefab = Entity.Null;
            Entity template = Entity.Null;
            RecordedBaseState snapshot;
            if (location.SourceKind == 0)
            {
                if (!BaseStateLoadScope.TryResolveMember(in location, in entity, _resolver.Snapshots,
                    out snapshot, out target, out bool skipped))
                    throw new PipelineFailureException(StoredErrorCode.BaseSourceMissing);
                if (skipped)
                {
                    _skipped.Add(location.EntityIndex);
                    return;
                }
            }
            else
            {
                if (entity.Id != BaseSourceIdentity.PrefabMember(location.Source, location.InstanceKey, location.MemberKey))
                    throw new PipelineFailureException(StoredErrorCode.BaseSourceMissing);
                (prefab, snapshot) = ResolvePrefab(location.Source);
                foreach (var member in snapshot.Members)
                    if (member.Key == location.MemberKey) { template = member.Entity; break; }
                if (template == Entity.Null && entity.Exists != 0) throw new PipelineFailureException(StoredErrorCode.BaseSourceMissing);
            }
            _slots[location.EntityIndex] = _baselines.Count;
            _baselines.Add(new Baseline(location, snapshot, target, prefab, template));
        }

        private (Entity Root, RecordedBaseState Snapshot) ResolvePrefab(Bytes16 source)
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

        public bool Skip(int entityIndex) => _skipped.Contains(entityIndex);

        public Entity FindTarget(int entityIndex)
        {
            int slot = _slots[entityIndex];
            if (slot < 0) return Entity.Null;
            var target = _baselines[slot].Target;
            return target != Entity.Null && EcsStructural.IsLiveLoadTarget(_manager, target) ? target : Entity.Null;
        }

        public bool IncludesNewTarget(int entityIndex, Entity target)
        {
            if (_slots[entityIndex] < 0 || FindTarget(entityIndex) != target) return false;
            var match = _region.Match;
            if (match.IsEmpty) return true;
            if (!RegisteredTypeQueries.TryCreateSelection(_manager, in match, out var query)) return false;
            using (query)
                return EcsStructural.IsLoadMappingTarget(_manager, query, target);
        }

        public PreparedDeltaLoad Complete(in MappingTable mapping, LoadDecodeSections saved, out LoadDecodeSections effective)
        {
            var registry = _lifetime.Registry.View;
            var rows = new List<DeltaFallbackRow>[registry.TypeCount];
            using var encodingScratch = new BufferScope();
            var ids = BuildReferenceIds(in registry, in mapping, encodingScratch);
            var prefabIds = new Dictionary<(Bytes16, ulong), EntityIdMap>();
            var existingPrefabs = new HashSet<(Bytes16, ulong)>();
            var prefabCreates = new Dictionary<(Bytes16, ulong), (Entity Prefab, Dictionary<ulong, int> Entries)>();
            var prefabRemovals = new Dictionary<(Bytes16, ulong), List<ulong>>();
            var sceneCreates = new List<int>();
            var prefabBindings = new List<(StoredPersistentId Id, Entity Template, Bytes16 Source, ulong InstanceKey, ulong MemberKey)>();
            foreach (var baseline in _baselines)
            {
                var location = baseline.Location;
                int entity = location.EntityIndex;
                if (baseline.Prefab != Entity.Null && mapping.RuntimeEntityOf[entity] != Entity.Null)
                    existingPrefabs.Add((location.Source, location.InstanceKey));
                if (baseline.Prefab != Entity.Null && _entities[entity].Exists == 0 &&
                    mapping.State[entity] == MappingState.None)
                {
                    var key = (location.Source, location.InstanceKey);
                    if (!prefabRemovals.TryGetValue(key, out var removedMembers))
                        prefabRemovals.Add(key, removedMembers = new List<ulong>());
                    removedMembers.Add(location.MemberKey);
                }
                if (_entities[entity].Exists == 0 || mapping.State[entity] is MappingState.Skipped or MappingState.OutOfRegion)
                    continue;
                if (mapping.RuntimeEntityOf[entity] == Entity.Null)
                {
                    if (baseline.Prefab == Entity.Null) sceneCreates.Add(entity);
                    else
                    {
                        var key = (location.Source, location.InstanceKey);
                        if (!prefabCreates.TryGetValue(key, out var batch))
                            prefabCreates.Add(key, batch = (baseline.Prefab, new Dictionary<ulong, int>()));
                        batch.Entries.Add(location.MemberKey, entity);
                    }
                }
                if (baseline.Prefab != Entity.Null)
                    prefabBindings.Add((_entities[entity].Id, baseline.Template, location.Source, location.InstanceKey, location.MemberKey));
                var removed = ReadRemovedTypes(in location, in registry);
                foreach (var value in baseline.Snapshot.Values)
                {
                    if (value.EntityKey != location.MemberKey || removed.Contains(value.TypeKey) ||
                        !registry.TryFindByTypeKey(value.TypeKey, out int typeIndex) ||
                        saved.SectionsByType[typeIndex].TryFindRow(entity, out _)) continue;
                    var type = registry.Types[typeIndex];
                    var rowIds = ids;
                    if (baseline.Prefab != Entity.Null && type.RefCount > 0)
                    {
                        var key = (location.Source, location.InstanceKey);
                        if (!prefabIds.TryGetValue(key, out rowIds))
                        {
                            rowIds = PrefabReferenceIds(in ids, in location, encodingScratch);
                            prefabIds.Add(key, rowIds);
                        }
                    }
                    using var valueScratch = new BufferScope();
                    var bytes = Encode(in type, typeIndex, in value, baseline.Snapshot.Bytes, in rowIds, valueScratch);
                    (rows[typeIndex] ??= new List<DeltaFallbackRow>()).Add(
                        new DeltaFallbackRow(entity, value.ElementCount, value.EnableState != 1, bytes));
                }
            }

            var effectiveSections = new DecodeSectionView[registry.TypeCount];
            for (int index = 0; index < effectiveSections.Length; index++)
            {
                var source = saved.SectionsByType[index];
                var type = registry.Types[index];
                effectiveSections[index] = rows[index] == null ? source :
                    DeltaValueSections.Merge(in source, in type, registry.Refs, rows[index], _buffers);
            }
            var paths = saved.Paths;
            effective = new LoadDecodeSections(in paths, effectiveSections);
            var requests = new List<PrefabCreationRequest>();
            foreach (var batch in prefabCreates)
            {
                if (existingPrefabs.Contains(batch.Key)) throw new PipelineFailureException(StoredErrorCode.CompatibilityFailed);
                prefabRemovals.TryGetValue(batch.Key, out var removedMembers);
                requests.Add(new PrefabCreationRequest(batch.Value.Prefab, batch.Value.Entries, removedMembers));
            }
            var protectedEntities = _buffers.OwnNative(new NativeParallelHashSet<Entity>(16, Allocator.Persistent));
            foreach (var section in _lifetime.BaseState.ReadySections())
                foreach (var member in section.Value.Members)
                    protectedEntities.Add(member.Entity);
            foreach (var entity in _lifetime.BaseState.LivePrefabMembers(_lifetime.PiState))
                protectedEntities.Add(entity);
            if (!_lifetime.BaseState.TryObserveLoad(new List<BaseStateSectionKey>(_prefabSections), out var prefabCheck))
                throw new PipelineFailureException(StoredErrorCode.BaseStateMissing);
            return new PreparedDeltaLoad(_slots.AsReadOnly(), protectedEntities.AsReadOnly(), PrefabHasType,
                plan => new CreateLoadPrefabInstancesStep(in plan, requests, _buffers, sceneCreates),
                prefabBindings.Count == 0 ? null : new RebindPrefabStep(_lifetime.BaseState, prefabBindings), prefabCheck);
        }

        private EntityIdMap PrefabReferenceIds(in EntityIdMap shared, in SavedDeltaLocation location, BufferScope scratch)
        {
            var positions = scratch.OwnNative(new UnsafeHashMap<Entity, int>(_entities.Length, Allocator.Persistent));
            foreach (var entry in shared.Positions) positions.TryAdd(entry.Key, entry.Value);
            foreach (var member in _baselines)
                if (member.Template != Entity.Null && member.Location.Source == location.Source &&
                    member.Location.InstanceKey == location.InstanceKey)
                    positions[member.Template] = member.Location.EntityIndex;
            var result = shared;
            result.Positions = positions.AsReadOnly();
            return result;
        }

        private sealed class RebindPrefabStep : IApplyStep
        {
            private readonly BaseStateRecorder _recorder;
            private readonly List<(StoredPersistentId Id, Entity Template, Bytes16 Source, ulong InstanceKey, ulong MemberKey)> _bindings;
            private readonly (Entity Template, Bytes16 Source, ulong InstanceKey, ulong MemberKey)[] _undo;
            private int _written;

            internal RebindPrefabStep(BaseStateRecorder recorder,
                List<(StoredPersistentId Id, Entity Template, Bytes16 Source, ulong InstanceKey, ulong MemberKey)> bindings)
            {
                _recorder = recorder;
                _bindings = bindings;
                _undo = new (Entity, Bytes16, ulong, ulong)[bindings.Count];
                recorder.ReservePrefabBindings(bindings.Count);
            }

            public StepResult Apply(ApplyContext context)
            {
                foreach (var binding in _bindings)
                {
                    _undo[_written++] = _recorder.ReadPrefabBinding(binding.Id);
                    _recorder.WritePrefabBinding(binding.Id, (binding.Template, binding.Source, binding.InstanceKey, binding.MemberKey));
                }
                return StepResult.Success;
            }

            public void Undo(ApplyContext context)
            {
                while (_written > 0)
                {
                    int index = --_written;
                    _recorder.WritePrefabBinding(_bindings[index].Id, _undo[index]);
                }
            }
        }

        private bool PrefabHasType(int slot, int typeIndex)
        {
            var baseline = _baselines[slot];
            if (baseline.Prefab == Entity.Null) return false;
            ulong typeKey = _lifetime.Registry.View.Types[typeIndex].TypeKey;
            foreach (var value in baseline.Snapshot.Values)
                if (value.EntityKey == baseline.Location.MemberKey && value.TypeKey == typeKey) return true;
            return false;
        }

        private HashSet<ulong> ReadRemovedTypes(in SavedDeltaLocation location, in CompiledRegistryView registry)
        {
            var result = new HashSet<ulong>();
            byte* bytes = (byte*)_data.Bytes.GetUnsafeReadOnlyPtr() + location.RemovedTypesOffset;
            for (int index = 0; index < location.RemovedTypeCount; index++)
            {
                ulong key = CanonicalFormat.ReadU64(bytes + index * sizeof(ulong));
                if (!registry.TryFindByTypeKey(key, out _) && _history?.IsArchived(key) != true)
                    throw new PipelineFailureException(StoredErrorCode.CompatibilityFailed);
                result.Add(key);
            }
            return result;
        }

        private EntityIdMap BuildReferenceIds(in CompiledRegistryView registry, in MappingTable mapping, BufferScope buffers)
        {
            var positions = buffers.OwnNative(new UnsafeHashMap<Entity, int>(_entities.Length, Allocator.Persistent));
            for (int index = 0; index < _entities.Length; index++)
            {
                if (mapping.RuntimeEntityOf[index] != Entity.Null) positions.TryAdd(mapping.RuntimeEntityOf[index], index);
                int slot = _slots[index];
                if (slot >= 0 && _baselines[slot].Target != Entity.Null) positions.TryAdd(_baselines[slot].Target, index);
            }
            var descriptors = buffers.OwnNative(new UnsafeHashMap<int, TypeDescriptor>(registry.TypeCount, Allocator.Persistent));
            foreach (var type in registry.Types) descriptors.TryAdd(type.TypeIndex, type);
            return new EntityIdMap { Positions = positions.AsReadOnly(), DescriptorsByTypeIndex = descriptors.AsReadOnly(),
                References = registry.Refs.IsCreated ? registry.Refs : buffers.AllocateArray<EntityRefDescriptor>(0).AsReadOnly() };
        }

        private NativeArray<byte>.ReadOnly Encode(in TypeDescriptor type, int index, in RecordedBaseValue row,
            NativeArray<byte>.ReadOnly snapshot, in EntityIdMap ids, BufferScope scratch)
        {
            var destination = _buffers.AllocateArray<byte>(checked(row.ElementCount * type.ElementSize));
            if (destination.Length == 0) return destination.AsReadOnly();
            var source = scratch.AllocateArray<byte>(row.Length);
            NativeArray<byte>.Copy(snapshot, row.Offset, source, 0, row.Length);
            var records = scratch.AllocateArray<ErrorRecord>(ErrorBuffer.Capacity);
            int count = 0, dropped = 0;
            var errors = new ErrorBuffer { Count = &count, DroppedCount = &dropped, Records = (ErrorRecord*)records.GetUnsafePtr() };
            var context = new EncodeContext { Type = type, Source = source, SourceRowCount = row.ElementCount,
                SourceRows = scratch.AllocateArray<int>(0), Destination = destination, EntityIds = ids, Errors = new ErrorWriter(&errors) };
            var args = new SectionArgs { TypeIndex = type.TypeIndex, Count = row.ElementCount, Context = &context };
            _lifetime.Registry.Schedulers[index].ScheduleEncode(in args, default).Complete();
            if (errors.WrittenCount != 0 || errors.Dropped != 0) throw new PipelineFailureException(StoredErrorCode.CompatibilityFailed);
            return destination.AsReadOnly();
        }

        private readonly struct Baseline
        {
            internal readonly SavedDeltaLocation Location;
            internal readonly RecordedBaseState Snapshot;
            internal readonly Entity Target, Prefab, Template;

            internal Baseline(SavedDeltaLocation location, RecordedBaseState snapshot, Entity target, Entity prefab, Entity template)
            {
                Location = location;
                Snapshot = snapshot;
                Target = target;
                Prefab = prefab;
                Template = template;
            }
        }
    }
}
