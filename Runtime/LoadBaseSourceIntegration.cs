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
        private readonly List<DeltaBaseline> _baselines = new();
        private readonly HashSet<int> _skipped = new();
        private readonly PrefabBaselineReader _prefabReader;
        private SaveDataView _data;

        internal LoadBaseSourceIntegration(SaveSystemLifetime lifetime, BaseSourceResolver resolver, BufferScope buffers,
            EntityManager manager, LockSchemaLayouts history, RestoreRegion region)
        {
            _lifetime = lifetime;
            _resolver = resolver;
            _buffers = buffers;
            _history = history;
            _manager = manager;
            _prefabReader = new PrefabBaselineReader(lifetime, manager, buffers);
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
                (prefab, snapshot) = _prefabReader.ResolvePrefab(location.Source);
                foreach (var member in snapshot.Members)
                    if (member.Key == location.MemberKey) { template = member.Entity; break; }
                if (template == Entity.Null && entity.Exists != 0) throw new PipelineFailureException(StoredErrorCode.BaseSourceMissing);
            }
            _slots[location.EntityIndex] = _baselines.Count;
            _baselines.Add(new DeltaBaseline(location, snapshot, target, prefab, template));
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
            var ids = BaseSourceReferenceResolver.BuildReferenceIds(_baselines, _slots, _entities.Length,
                in registry, in mapping, encodingScratch);
            var prefabIds = new Dictionary<(Bytes16, ulong), EntityIdMap>();
            var planner = new PrefabRestorePlanner();
            foreach (var baseline in _baselines)
            {
                var location = baseline.Location;
                int entity = location.EntityIndex;
                if (!planner.Include(in baseline, in mapping, _entities[entity])) continue;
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
                            rowIds = BaseSourceReferenceResolver.PrefabReferenceIds(_baselines, _entities.Length,
                                in ids, in location, encodingScratch);
                            prefabIds.Add(key, rowIds);
                        }
                    }
                    using var valueScratch = new BufferScope();
                    var bytes = DeltaValueEncoder.Encode(_lifetime.Registry.Schedulers[typeIndex], _buffers,
                        in type, in value, baseline.Snapshot.Bytes, in rowIds, valueScratch);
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
            var requests = planner.BuildRequests();
            var protectedEntities = _buffers.OwnNative(new NativeParallelHashSet<Entity>(16, Allocator.Persistent));
            foreach (var section in _lifetime.BaseState.ReadySections())
                foreach (var member in section.Value.Members)
                    protectedEntities.Add(member.Entity);
            foreach (var entity in _lifetime.BaseState.LivePrefabMembers(_lifetime.PiState))
                protectedEntities.Add(entity);
            if (!_lifetime.BaseState.TryObserveLoad(_prefabReader.ObservedSections(), out var prefabCheck))
                throw new PipelineFailureException(StoredErrorCode.BaseStateMissing);
            var sceneCreates = planner.SceneCreates;
            return new PreparedDeltaLoad(_slots.AsReadOnly(), protectedEntities.AsReadOnly(), PrefabHasType,
                plan => new CreateLoadPrefabInstancesStep(in plan, requests, _buffers, sceneCreates),
                planner.Bindings.Count == 0 ? null : new RebindPrefabStep(_lifetime.BaseState, planner.Bindings), prefabCheck);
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
    }
}
