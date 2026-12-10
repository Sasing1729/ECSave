using System;
using System.Collections.Generic;
using ECSave.Application.Execution;
using ECSave.Application.Pipeline;
using ECSave.Application.Tracking;
using ECSave.Dod.Store;
using ECSave.EcsGateway.Managed;
using Unity.Collections;
using Unity.Entities;

namespace ECSave.Application.BaseSource
{
    internal sealed class BaseStateRecorder : IDerivedIdentityLookup, IDisposable
    {
        private readonly EntityManager _manager;
        private readonly CompiledRegistryView _registry;
        private readonly BaseStateSectionVersions _versions = new();
        private readonly Dictionary<BaseStateSectionKey, (BufferScope Buffers, RecordedBaseState Snapshot, Entity LoadMarker)> _records = new();
        private readonly Dictionary<Entity, (BaseStateSectionKey Section, StoredPersistentId Id, ulong MemberKey)> _identities = new();
        private readonly Dictionary<(Bytes16 Source, ulong Key), Entity> _prefabInstances = new();
        private readonly Dictionary<StoredPersistentId, (Entity Template, Bytes16 Source, ulong InstanceKey, ulong MemberKey)> _prefabBindings = new();
        private BaseStateStreamingObserver _streaming;
        private Action<Entity, StoredPersistentId> _releaseUnloaded;
        private bool _disposed;
        internal SubSceneInstances Scenes { get; }

        internal BaseStateRecorder(EntityManager manager, in CompiledRegistryView registry)
        {
            _manager = manager;
            _registry = registry;
            Scenes = new SubSceneInstances(manager);
        }

        internal void AttachToInitialization(World world)
        {
            ThrowIfDisposed();
            if (_streaming == null) _streaming = new BaseStateStreamingObserver(world, this);
        }

        internal void ReleaseUnloadedThrough(TrackingCoordinator tracking) =>
            _releaseUnloaded = tracking.ReleaseUnloadedDerived;

        internal BaseSourceMemberError ObserveStreamingSection(Bytes16 sceneGuid, ulong instanceKey,
            in BaseSourceSection section, out Entity invalidMember)
        {
            ThrowIfDisposed();
            if (section.State == BaseSourceSectionState.Loaded &&
                section.LoadMarker != Entity.Null && EcsStructural.EntityExists(_manager, section.LoadMarker))
                return RecordLoadedSection(sceneGuid, in section, out invalidMember, instanceKey);

            Invalidate(new BaseStateSectionKey(sceneGuid, section.Index, instanceKey));
            invalidMember = Entity.Null;
            return BaseSourceMemberError.SectionNotLoaded;
        }

        internal BaseSourceMemberError RecordLoadedSection(Bytes16 sceneGuid, in BaseSourceSection section,
            out Entity invalidMember, ulong instanceKey = 0)
        {
            ThrowIfDisposed();
            var key = new BaseStateSectionKey(sceneGuid, section.Index, instanceKey);
            invalidMember = Entity.Null;
            if (section.State != BaseSourceSectionState.Loaded)
            {
                Invalidate(key);
                return BaseSourceMemberError.SectionNotLoaded;
            }
            if (_records.TryGetValue(key, out var existing))
            {
                if (existing.LoadMarker == section.LoadMarker) return BaseSourceMemberError.None;
                Invalidate(key);
                if (section.LoadMarker == Entity.Null) return BaseSourceMemberError.SectionNotLoaded;
            }
            var buffers = new BufferScope();
            try
            {
                EcsStructural.CompleteForSnapshot(_manager);
                using var sections = new NativeArray<BaseSourceSection>(new[] { section }, Allocator.Temp);
                var members = buffers.AllocateList<BaseSourceMember>();
                var error = EcsBaseSource.ReadLoadedMembers(_manager, sections.AsReadOnly(), members, out invalidMember);
                if (error != BaseSourceMemberError.None) return error;
                foreach (var member in members)
                {
                    if (EcsBaseSource.IsPrefab(_manager, member.Entity)) continue;
                    if (_identities.TryGetValue(member.Entity, out var identity) && _versions.IsReady(identity.Section))
                    {
                        invalidMember = member.Entity;
                        return BaseSourceMemberError.DuplicateKey;
                    }
                }

                using var keys = new NativeHashSet<ulong>(members.Length, Allocator.Temp);
                foreach (var member in members) keys.Add(member.Key);
                foreach (var entry in _records)
                {
                    if (entry.Key.SceneGuid != sceneGuid || entry.Key.InstanceKey != instanceKey ||
                        !_versions.IsReady(entry.Key)) continue;
                    foreach (var recorded in entry.Value.Snapshot.Members)
                    {
                        if (!keys.Contains(recorded.Key)) continue;
                        invalidMember = recorded.Entity;
                        return BaseSourceMemberError.DuplicateKey;
                    }
                }

                var rows = buffers.AllocateList<RecordedBaseValue>();
                var bytes = buffers.AllocateList<byte>();
                foreach (var member in members)
                {
                    foreach (var type in _registry.Types)
                    {
                        if (type.Kind == TypeKind.ChunkComponent) continue;
                        var component = EcsTypes.GetLoadComponentType(type.Kind, type.TypeIndex);
                        if (!EcsStructural.HasLoadType(_manager, member.Entity, component)) continue;

                        bool shared = type.Kind == TypeKind.SharedComponent;
                        int size = shared ? type.RuntimeSize : EcsRemovedValues.Measure(_manager, member.Entity, component, type.RuntimeSize);
                        int offset = bytes.Length;
                        bytes.ResizeUninitialized(checked(offset + size));
                        var value = bytes.AsArray().GetSubArray(offset, size);
                        bool enabled = true;
                        if (shared)
                        {
                            var handle = EcsTypes.GetSharedComponentReadHandle(_manager, type.TypeIndex);
                            EcsStructural.CopySharedLoadValue(EcsStructural.GetApplyChunk(_manager, member.Entity),
                                component, ref handle, value, 0, size);
                        }
                        else enabled = EcsRemovedValues.Capture(_manager, member.Entity, component, type.RuntimeSize, value);

                        byte enableState = (type.Flags & TypeFlags.Enableable) == 0 ? (byte)0 : enabled ? (byte)2 : (byte)1;
                        int elements = type.Kind == TypeKind.Buffer ? size / type.RuntimeSize : 1;
                        rows.Add(new RecordedBaseValue(member.Key, type.TypeKey, elements, enableState, offset, size));
                    }
                }

                var snapshot = new RecordedBaseState(members.AsArray().AsReadOnly(), rows.AsArray().AsReadOnly(),
                    bytes.AsArray().AsReadOnly());
                _records.Add(key, (buffers, snapshot, section.LoadMarker));
                var loadMarker = section.LoadMarker;
                try
                {
                    foreach (var member in snapshot.Members)
                        if (!EcsBaseSource.IsPrefab(_manager, member.Entity))
                            _identities[member.Entity] = (key,
                                BaseSourceIdentity.SubSceneMember(sceneGuid, instanceKey, member.Key), member.Key);
                    _versions.PublishRecorded(key, loadMarker == Entity.Null ? null : () => EcsStructural.EntityExists(_manager, loadMarker));
                }
                catch
                {
                    _versions.Invalidate(key);
                    _records.Remove(key);
                    RemoveIdentities(key, in snapshot);
                    throw;
                }
                buffers = null;
                return BaseSourceMemberError.None;
            }
            finally { buffers?.Dispose(); }
        }

        internal bool TryGet(BaseStateSectionKey key, out RecordedBaseState snapshot)
        {
            bool found = _records.TryGetValue(key, out var record);
            snapshot = record.Snapshot;
            return found;
        }

        internal bool TryObserveLoad(IReadOnlyList<BaseStateSectionKey> sections, out IBaseStateApplyCheck applyCheck)
        {
            ThrowIfDisposed();
            return _versions.TryObserve(sections, out applyCheck);
        }

        internal bool IsReady(BaseStateSectionKey key) => _versions.IsReady(key);
        internal int UnrecordedCount => _streaming?.UnrecordedCount ?? 0;

        internal IEnumerable<KeyValuePair<BaseStateSectionKey, RecordedBaseState>> ReadySections()
        {
            foreach (var entry in _records)
                if (IsReady(entry.Key))
                    yield return new KeyValuePair<BaseStateSectionKey, RecordedBaseState>(entry.Key, entry.Value.Snapshot);
        }

        public bool TryGetDerived(Entity entity, out StoredPersistentId id)
        {
            if (_identities.TryGetValue(entity, out var identity) && IsReady(identity.Section))
            {
                id = identity.Id;
                return true;
            }
            id = default;
            return false;
        }

        internal bool TryGetStableReference(Entity entity, out BaseStateReference reference)
        {
            reference = default;
            if (!_identities.TryGetValue(entity, out var identity) || !IsReady(identity.Section)) return false;
            reference = new BaseStateReference
            {
                Kind = BaseStateReferenceKind.Source,
                Source = identity.Section.SceneGuid,
                InstanceKey = identity.Section.InstanceKey,
                EntityKey = identity.MemberKey,
            };
            return true;
        }

        internal void RegisterPrefabInstance(TrackingCoordinator tracking, Entity prefab, Entity instanceRoot, ulong instanceKey)
        {
            ThrowIfDisposed();
            using var matches = new NativeList<PrefabMemberMatch>(Allocator.Temp);
            var error = PrefabMemberMatching.Match(_manager, prefab, instanceRoot, matches, out var invalidMember);
            if (error != PrefabMemberError.None)
                throw new ArgumentException($"Invalid Prefab member {invalidMember}: {error}.", nameof(instanceRoot));

            Bytes16 source = default;
            BaseStateSectionKey rootSection = default;
            foreach (var match in matches)
            {
                if (match.Prefab != prefab) continue;
                if (!TryGetRecordedPrefabSection(prefab, out rootSection))
                    throw new InvalidOperationException("The Prefab has no recorded Base State.");
                source = BaseSourceIdentity.PrefabSource(rootSection.SceneGuid, match.Key);
                break;
            }
            var key = (source, instanceKey);
            if (_prefabInstances.TryGetValue(key, out var existing) && EcsStructural.IsLiveLoadTarget(_manager, existing))
                throw new InvalidOperationException("The Prefab instance key already has a live instance.");

            var bindings = new (Entity Entity, StoredPersistentId Id)[matches.Length];
            for (int index = 0; index < matches.Length; index++)
            {
                var match = matches[index];
                if (TryGetDerived(match.Instance, out _) ||
                    !TryGetRecordedPrefabSection(match.Prefab, out var memberSection) ||
                    memberSection.SceneGuid != rootSection.SceneGuid || memberSection.InstanceKey != rootSection.InstanceKey)
                    throw new InvalidOperationException("The members must belong to the recorded Prefab and an unregistered instance.");
                bindings[index] = (match.Instance, BaseSourceIdentity.PrefabMember(source, instanceKey, match.Key));
            }

            _prefabInstances.EnsureCapacity(checked(_prefabInstances.Count + 1));
            _prefabBindings.EnsureCapacity(checked(_prefabBindings.Count + bindings.Length));
            tracking.RegisterDerivedBatch(bindings);
            _prefabInstances[key] = instanceRoot;
            for (int index = 0; index < bindings.Length; index++)
            {
                var match = matches[index];
                _prefabBindings[bindings[index].Id] = (match.Prefab, source, instanceKey, match.Key);
            }
        }

        internal bool TryGetPrefabBaseline(StoredPersistentId id, out SavedBaseSource source, out ulong memberKey,
            out RecordedBaseState snapshot)
        {
            source = default;
            memberKey = 0;
            snapshot = default;
            if (!_prefabBindings.TryGetValue(id, out var binding) ||
                !TryGetRecordedPrefabSection(binding.Template, out var section) || !TryGet(section, out snapshot))
                return false;
            source = new SavedBaseSource(1, binding.Source, binding.InstanceKey);
            memberKey = binding.MemberKey;
            return true;
        }

        internal IEnumerable<Entity> LivePrefabMembers(PiStateManager state)
        {
            foreach (var id in _prefabBindings.Keys)
                if (state.TryGet(id, out var current) && current.Exists && current.Entity != Entity.Null)
                    yield return current.Entity;
        }

        internal void ReservePrefabBindings(int count) => _prefabBindings.EnsureCapacity(checked(_prefabBindings.Count + count));

        internal (Entity Template, Bytes16 Source, ulong InstanceKey, ulong MemberKey) ReadPrefabBinding(StoredPersistentId id) =>
            _prefabBindings.TryGetValue(id, out var binding) ? binding : default;

        internal void WritePrefabBinding(StoredPersistentId id, (Entity Template, Bytes16 Source, ulong InstanceKey, ulong MemberKey) binding)
        {
            if (binding.Template == Entity.Null) _prefabBindings.Remove(id);
            else _prefabBindings[id] = binding;
        }

        internal IEnumerable<Entity> FindPrefabRoots(Bytes16 source)
        {
            foreach (var record in ReadySections())
                foreach (var member in record.Value.Members)
                {
                    if (!EcsStructural.EntityExists(_manager, member.Entity) ||
                        !EcsBaseSource.IsPrefab(_manager, member.Entity) ||
                        BaseSourceIdentity.PrefabSource(record.Key.SceneGuid, member.Key) != source) continue;
                    yield return member.Entity;
                }
        }

        internal bool TryGetRecordedPrefabSection(Entity prefab, out BaseStateSectionKey section)
        {
            foreach (var entry in _records)
            {
                if (!IsReady(entry.Key)) continue;
                foreach (var member in entry.Value.Snapshot.Members)
                    if (member.Entity == prefab)
                    {
                        section = entry.Key;
                        return true;
                    }
            }
            section = default;
            return false;
        }

        internal SectionLoadFailure GetStreamingFailure(BaseStateSectionKey key) =>
            _streaming?.GetFailure(key) ?? SectionLoadFailure.None;

        internal bool IsSectionLoaded(BaseStateSectionKey key)
        {
            if (Scenes.Find(BaseStateStreamingObserver.ToRuntimeGuid(key.SceneGuid), key.InstanceKey, out var scene) != SubSceneLookup.Found)
                return false;
            using var sections = new NativeList<BaseSourceSection>(Allocator.Temp);
            if (!EcsBaseSource.TryReadSections(_manager, scene, sections)) return false;
            foreach (var section in sections)
                if (section.Index == key.Section) return section.State == BaseSourceSectionState.Loaded;
            return false;
        }

        internal void Invalidate(BaseStateSectionKey key)
        {
            bool unloaded = !_versions.IsReady(key);
            if (unloaded && _releaseUnloaded != null && _records.TryGetValue(key, out var unloading))
                foreach (var member in unloading.Snapshot.Members)
                    if (_identities.TryGetValue(member.Entity, out var identity) && identity.Section.Equals(key))
                        _releaseUnloaded(member.Entity, identity.Id);
            _versions.Invalidate(key);
            if (!_records.Remove(key, out var record)) return;
            RemoveIdentities(key, in record.Snapshot);
            record.Buffers.Dispose();
        }

        private void RemoveIdentities(BaseStateSectionKey key, in RecordedBaseState snapshot)
        {
            foreach (var member in snapshot.Members)
                if (_identities.TryGetValue(member.Entity, out var identity) && identity.Section.Equals(key))
                    _identities.Remove(member.Entity);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _streaming?.Dispose();
            foreach (var entry in _records)
            {
                _versions.Invalidate(entry.Key);
                entry.Value.Buffers.Dispose();
            }
            _records.Clear();
            _identities.Clear();
            _prefabInstances.Clear();
            _prefabBindings.Clear();
        }

        private void ThrowIfDisposed()
        {
            if (_disposed) throw new ObjectDisposedException(nameof(BaseStateRecorder));
        }
    }

    internal readonly struct RecordedBaseState
    {
        internal NativeArray<BaseSourceMember>.ReadOnly Members { get; }
        internal NativeArray<RecordedBaseValue>.ReadOnly Values { get; }
        internal NativeArray<byte>.ReadOnly Bytes { get; }

        internal RecordedBaseState(NativeArray<BaseSourceMember>.ReadOnly members,
            NativeArray<RecordedBaseValue>.ReadOnly values, NativeArray<byte>.ReadOnly bytes)
        {
            Members = members;
            Values = values;
            Bytes = bytes;
        }

        internal RecordedBaseState CopyTo(BufferScope buffers) =>
            new RecordedBaseState(Copy(Members, buffers), Copy(Values, buffers), Copy(Bytes, buffers));

        private static NativeArray<T>.ReadOnly Copy<T>(NativeArray<T>.ReadOnly source, BufferScope buffers) where T : struct
        {
            var destination = buffers.AllocateArray<T>(source.Length, NativeArrayOptions.UninitializedMemory);
            NativeArray<T>.Copy(source, destination);
            return destination.AsReadOnly();
        }
    }
}
