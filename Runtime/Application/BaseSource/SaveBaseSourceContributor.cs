using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using ECSave.Application.Execution;
using ECSave.Application.Pipeline;
using ECSave.Application.Registry;
using ECSave.Application.Tracking;
using ECSave.Codec.Store;
using ECSave.Dod.Store;
using ECSave.Model;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using Unity.Jobs;

namespace ECSave.Application.BaseSource
{
    internal sealed unsafe class SaveBaseSourceContributor : IBaseSourceSaveContributor
    {
        private readonly BaseStateRecorder _recorder;
        private readonly CompiledRegistry _registry;
        private readonly TrackingCoordinator _tracking;
        private readonly BaseSourceSettings _settings;
        private readonly BufferScope _buffers;
        private readonly Dictionary<StoredPersistentId, Member> _members = new();
        private readonly List<SavedSubScene> _scenes = new();

        internal SaveBaseSourceContributor(BaseStateRecorder recorder, CompiledRegistry registry, TrackingCoordinator tracking,
            BaseSourceSettings settings, BufferScope buffers)
        {
            _recorder = recorder;
            _registry = registry;
            _tracking = tracking;
            _settings = settings;
            _buffers = buffers;
        }

        public bool IsEnabled => true;
        public int CountUnrecorded() => _recorder.UnrecordedCount;

        public JobHandle ScheduleDelta(in SaveDeltaInput input, JobHandle dependency, out DeltaResult result)
        {
            dependency.Complete();
            CaptureBaselines();
            var active = new Dictionary<Entity, Member>();
            foreach (var pi in input.PiStates)
            {
                if (pi.Id.Kind != StoredPersistentIdKind.Derived) continue;
                if (!_members.TryGetValue(pi.Id, out var member))
                {
                    if (!_recorder.TryGetPrefabBaseline(pi.Id, out var source, out ulong key, out var snapshot))
                        throw new PipelineFailureException(StoredErrorCode.BaseStateMissing);
                    member = AddMember(pi.Id, source, key, uint.MaxValue, in snapshot);
                }
                if (pi.Exists && !active.TryAdd(pi.Entity, member))
                    throw new PipelineFailureException(StoredErrorCode.SnapshotInconsistent);
            }
            var snapshotData = input.Snapshot;
            var registry = _registry.View;
            for (int index = 0; index < snapshotData.TypeCount; index++)
            {
                var type = registry.Types[index];
                if (type.Kind == TypeKind.ChunkComponent) continue;
                CompactType(ref snapshotData, index, in type, active);
            }
            result = new DeltaResult { Snapshot = snapshotData };
            return default;
        }

        private void CaptureBaselines()
        {
            var registry = _registry.View;
            var sceneHashes = new Dictionary<(Bytes16 Guid, ulong Key), List<BaseStateSectionHash>>();
            foreach (var entry in _recorder.ReadySections())
            {
                var key = entry.Key;
                var snapshot = entry.Value;
                var identity = (key.SceneGuid, key.InstanceKey);
                if (!sceneHashes.TryGetValue(identity, out var list))
                    sceneHashes.Add(identity, list = new List<BaseStateSectionHash>());
                var hash = BaseStateCanonicalHasher.Compute(key.Section, in snapshot, in registry,
                    _registry.Schedulers, IdentifyReference);
                if (!hash.HasValue) throw new PipelineFailureException(StoredErrorCode.CompatibilityFailed);
                list.Add(new BaseStateSectionHash { Section = key.Section, Hash = hash.Value });
                var source = new SavedBaseSource(0, key.SceneGuid, key.InstanceKey);
                foreach (var member in snapshot.Members)
                    if (_recorder.TryGetDerived(member.Entity, out var id))
                        AddMember(id, source, member.Key, (uint)key.Section, in snapshot);
            }
            var declared = new HashSet<Guid>();
            foreach (var scene in sceneHashes)
            {
                using var hashes = new NativeArray<BaseStateSectionHash>(scene.Value.ToArray(), Allocator.Temp);
                if (!BaseStateContentHash.TryCombineSections(hashes, out var hash))
                    throw new PipelineFailureException(StoredErrorCode.SnapshotInconsistent);
                var sections = new uint[hashes.Length];
                for (int i = 0; i < sections.Length; i++) sections[i] = (uint)hashes[i].Section;
                Guid guid = Guid.ParseExact(BaseStateStreamingObserver.ToRuntimeGuid(scene.Key.Guid).ToString(), "N");
                declared.Add(guid);
                var mode = _settings.RestoreModes.TryGetValue(guid, out var setting) ? setting : RestoreMode.Required;
                _scenes.Add(new SavedSubScene(scene.Key.Guid, scene.Key.Key, mode, hash, sections));
            }
            foreach (var entry in _settings.RestoreModes)
            {
                if (declared.Contains(entry.Key)) continue;
                var guid = BaseStateStreamingObserver.ToSavedGuid(new Hash128(entry.Key.ToString("N")));
                _scenes.Add(new SavedSubScene(guid, 0, entry.Value, default, Array.Empty<uint>()));
            }
            _scenes.Sort((left, right) => Compare(left.Guid, left.InstanceKey, right.Guid, right.InstanceKey));
        }

        private BaseStateReference IdentifyReference(Entity entity)
        {
            if (_recorder.TryGetStableReference(entity, out var reference)) return reference;
            return _tracking.TryGetPersistentId(entity, out var id)
                ? new BaseStateReference { Kind = BaseStateReferenceKind.PersistentId, PersistentId = id } : default;
        }

        private Member AddMember(StoredPersistentId id, SavedBaseSource source, ulong key, uint section, in RecordedBaseState snapshot)
        {
            var member = new Member(source, key, section, snapshot.Bytes);
            foreach (var row in snapshot.Values)
                if (row.EntityKey == key) member.Unseen.Add(row.TypeKey, row);
            _members.Add(id, member);
            return member;
        }

        private static void CompactType(ref SnapshotData snapshot, int typeIndex, in TypeDescriptor type,
            Dictionary<Entity, Member> active)
        {
            var layout = snapshot.Types[typeIndex];
            int written = 0, elements = 0;
            byte* bytes = (byte*)snapshot.Values.GetUnsafePtr();
            for (int row = 0; row < layout.EntityCount; row++)
            {
                var entity = snapshot.Entities[layout.EntityOffset + row];
                int count = 1, readOffset = layout.ValueByteOffset + row * type.RuntimeSize;
                int shared = 0;
                if (type.Kind == TypeKind.Buffer)
                {
                    var span = snapshot.BufferRanges[layout.BufferRangeOffset + row];
                    count = span.y;
                    readOffset = layout.BufferElementByteOffset + span.x * type.RuntimeSize;
                }
                else if (type.Kind == TypeKind.SharedComponent)
                {
                    shared = snapshot.SharedValueIds[layout.SharedValueIdOffset + row];
                    readOffset = layout.ValueByteOffset + shared * type.RuntimeSize;
                }
                int length = count * type.RuntimeSize;
                byte enabled = layout.EnableBitsLength == 0 ? (byte)0 :
                    ((snapshot.EnableBits[layout.EnableBitsOffset + (row >> 3)] & (1 << (row & 7))) != 0 ? (byte)2 : (byte)1);
                if (active.TryGetValue(entity, out var member) && member.Unseen.Remove(type.TypeKey, out var baseline) &&
                    baseline.EnableState == enabled && baseline.ElementCount == count && baseline.Length == length &&
                    (length == 0 || UnsafeUtility.MemCmp(bytes + readOffset,
                        (byte*)member.Bytes.GetUnsafeReadOnlyPtr() + baseline.Offset, length) == 0))
                    continue;
                snapshot.Entities[layout.EntityOffset + written] = entity;
                if (type.Kind == TypeKind.Buffer)
                {
                    int target = layout.BufferElementByteOffset + elements * type.RuntimeSize;
                    if (length != 0 && target != readOffset) UnsafeUtility.MemMove(bytes + target, bytes + readOffset, length);
                    snapshot.BufferRanges[layout.BufferRangeOffset + written] = new Unity.Mathematics.int2(elements, count);
                    elements += count;
                }
                else if (type.Kind == TypeKind.SharedComponent)
                    snapshot.SharedValueIds[layout.SharedValueIdOffset + written] = shared;
                else if (length != 0 && written != row)
                    UnsafeUtility.MemMove(bytes + layout.ValueByteOffset + written * type.RuntimeSize, bytes + readOffset, length);
                if (enabled != 0)
                {
                    int index = layout.EnableBitsOffset + (written >> 3);
                    int bit = 1 << (written & 7);
                    snapshot.EnableBits[index] = (byte)((snapshot.EnableBits[index] & ~bit) | (enabled == 2 ? bit : 0));
                }
                written++;
            }
            layout.EntityCount = written;
            if (layout.EnableBitsLength != 0) layout.EnableBitsLength = (written + 7) / 8;
            if (type.Kind == TypeKind.Buffer) layout.BufferElementByteLength = elements * type.RuntimeSize;
            if (type.Kind == TypeKind.Component)
            {
                layout.ValueCount = written;
                layout.ValueByteLength = written * type.RuntimeSize;
            }
            snapshot.Types[typeIndex] = layout;
        }

        public void EncodeSection(in BaseSourceEncodeInput input, out SectionBytes section)
        {
            var table = input.Table;
            var sourceSet = new Dictionary<(byte, Bytes16, ulong), SavedBaseSource>();
            var entries = new List<(Member Member, bool Exists)>();
            for (int row = 0; row < table.PiCount; row++)
            {
                if (table.StateMarker[row] == 0) continue;
                var id = new StoredPersistentId(StoredPersistentIdKind.Derived, table.IdentityType[row], table.Low[row], table.High[row]);
                if (!_members.TryGetValue(id, out var member)) throw new PipelineFailureException(StoredErrorCode.BaseStateMissing);
                sourceSet[SourceKey(member.Source)] = member.Source;
                entries.Add((member, table.Exists[row] != 0));
            }
            var sources = new List<SavedBaseSource>(sourceSet.Values);
            sources.Sort((left, right) => left.Kind != right.Kind ? left.Kind.CompareTo(right.Kind) :
                Compare(left.Identity, left.InstanceKey, right.Identity, right.InstanceKey));
            var sourceIndices = new Dictionary<(byte, Bytes16, ulong), uint>();
            for (int index = 0; index < sources.Count; index++) sourceIndices.Add(SourceKey(sources[index]), (uint)index);
            var deltas = new List<SavedBaseDelta>(entries.Count);
            foreach (var entry in entries)
            {
                var removed = entry.Exists ? new List<ulong>(entry.Member.Unseen.Keys) : new List<ulong>();
                removed.Sort();
                var member = entry.Member;
                deltas.Add(new SavedBaseDelta(sourceIndices[SourceKey(member.Source)], member.Key, member.Section, removed));
            }
            var bytes = BaseSourceSectionWriter.Encode(_scenes, sources, deltas, _buffers, out var range,
                input.RequireInstanceScopedSubScenes);
            section = new SectionBytes { Bytes = bytes, Range = range };
        }

        private static (byte, Bytes16, ulong) SourceKey(SavedBaseSource source) => (source.Kind, source.Identity, source.InstanceKey);

        private static int Compare(Bytes16 left, ulong leftKey, Bytes16 right, ulong rightKey)
        {
            int first = BinaryPrimitives.ReverseEndianness(left.Low).CompareTo(BinaryPrimitives.ReverseEndianness(right.Low));
            if (first != 0) return first;
            int last = BinaryPrimitives.ReverseEndianness(left.High).CompareTo(BinaryPrimitives.ReverseEndianness(right.High));
            return last != 0 ? last : leftKey.CompareTo(rightKey);
        }

        private sealed class Member
        {
            internal readonly SavedBaseSource Source;
            internal readonly ulong Key;
            internal readonly uint Section;
            internal readonly NativeArray<byte>.ReadOnly Bytes;
            internal readonly Dictionary<ulong, RecordedBaseValue> Unseen = new();

            internal Member(SavedBaseSource source, ulong key, uint section, NativeArray<byte>.ReadOnly bytes)
            {
                Source = source;
                Key = key;
                Section = section;
                Bytes = bytes;
            }
        }
    }
}
