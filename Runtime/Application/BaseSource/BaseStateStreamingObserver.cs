using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using ECSave.EcsGateway.Managed;
using Unity.Collections;
using Unity.Entities;

namespace ECSave.Application.BaseSource
{
    internal sealed class BaseStateStreamingObserver : IBaseStateTick, IDisposable
    {
        private readonly World _world;
        private readonly EntityManager _manager;
        private readonly BaseStateRecorder _recorder;
        private readonly BaseStateRecorderSystem _system;
        private readonly Dictionary<Entity, (Entity Marker, BaseSourceMemberError Error)> _observedLoads = new();
        private readonly Dictionary<(Hash128 Guid, ulong Key), Entity> _scenes = new();
        private readonly HashSet<BaseStateSectionKey> _ready = new();
        private readonly HashSet<BaseStateSectionKey> _current = new();
        private readonly Dictionary<BaseStateSectionKey, SectionLoadFailure> _failed = new();
        private readonly List<Entity> _expired = new();

        internal BaseStateStreamingObserver(World world, BaseStateRecorder recorder)
        {
            _world = world;
            _manager = EcsWorld.GetEntityManager(world);
            _recorder = recorder;
            Scan(baseline: true);
            _system = BaseStateRecorderSystem.AttachToInitialization(world, this);
        }

        public void Tick() => Scan(baseline: false);

        private void Scan(bool baseline)
        {
            _recorder.Scenes.RemoveDestroyedScenes();
            _scenes.Clear();
            _current.Clear();
            _failed.Clear();
            using var sceneEntities = EcsBaseSource.ReadScenes(_manager, Allocator.Temp);
            foreach (var scene in sceneEntities)
            {
                if (!EcsBaseSource.TryGetSceneGuid(_manager, scene, out var guid)) continue;
                var identity = (guid, _recorder.Scenes.KeyOf(scene));
                if (!_scenes.TryAdd(identity, scene)) _scenes[identity] = Entity.Null;
            }

            using var sections = new NativeList<BaseSourceSection>(Allocator.Temp);
            foreach (var scene in sceneEntities)
            {
                if (!EcsBaseSource.TryGetSceneGuid(_manager, scene, out var guid) ||
                    !EcsBaseSource.TryReadSections(_manager, scene, sections)) continue;
                ulong key = _recorder.Scenes.KeyOf(scene);
                var bytes = ToSavedGuid(guid);
                bool canRecord = !baseline && _scenes[(guid, key)] == scene;
                foreach (var section in sections)
                {
                    var sectionKey = new BaseStateSectionKey(bytes, section.Index, key);
                    var result = ObserveSection(bytes, key, in section, canRecord);
                    if (!canRecord || result != BaseSourceMemberError.None)
                    {
                        if ((!baseline && !canRecord) || section.State == BaseSourceSectionState.Failed)
                            _failed[sectionKey] = SectionLoadFailure.Failed;
                        else if (section.State == BaseSourceSectionState.Loaded)
                            _failed[sectionKey] = SectionLoadFailure.InitialStateUnavailable;
                        continue;
                    }
                    _recorder.Scenes.MarkRecorded(scene);
                    _current.Add(sectionKey);
                }
            }

            foreach (var key in _ready)
                if (!_current.Contains(key)) _recorder.Invalidate(key);
            _ready.Clear();
            _ready.UnionWith(_current);
            foreach (var metadata in _observedLoads.Keys)
                if (!EcsStructural.EntityExists(_manager, metadata)) _expired.Add(metadata);
            foreach (var metadata in _expired) _observedLoads.Remove(metadata);
            _expired.Clear();
        }

        internal SectionLoadFailure GetFailure(BaseStateSectionKey key) =>
            _failed.TryGetValue(key, out var failure) ? failure : SectionLoadFailure.None;

        internal int UnrecordedCount => _failed.Count;

        internal BaseSourceMemberError ObserveSection(Bytes16 guid, ulong key,
            in BaseSourceSection section, bool canRecord)
        {
            if (section.State != BaseSourceSectionState.Loaded)
            {
                _observedLoads.Remove(section.Metadata);
                return BaseSourceMemberError.SectionNotLoaded;
            }

            if (_observedLoads.TryGetValue(section.Metadata, out var observed) &&
                (observed.Marker == Entity.Null || observed.Marker == section.LoadMarker))
            {
                if (observed.Error == BaseSourceMemberError.None &&
                    !_recorder.IsReady(new BaseStateSectionKey(guid, section.Index, key)))
                    return BaseSourceMemberError.SectionNotLoaded;
                return observed.Error;
            }

            _observedLoads[section.Metadata] = (section.LoadMarker, BaseSourceMemberError.SectionNotLoaded);
            if (!canRecord) return BaseSourceMemberError.SectionNotLoaded;
            var result = _recorder.ObserveStreamingSection(guid, key, in section, out _);
            _observedLoads[section.Metadata] = (section.LoadMarker, result);
            return result;
        }

        internal static Bytes16 ToSavedGuid(Hash128 guid)
        {
            string hex = guid.ToString();
            return new Bytes16(
                BinaryPrimitives.ReverseEndianness(ulong.Parse(hex.AsSpan(0, 16), NumberStyles.HexNumber, CultureInfo.InvariantCulture)),
                BinaryPrimitives.ReverseEndianness(ulong.Parse(hex.AsSpan(16, 16), NumberStyles.HexNumber, CultureInfo.InvariantCulture)));
        }

        internal static Hash128 ToRuntimeGuid(Bytes16 guid) =>
            new Hash128($"{BinaryPrimitives.ReverseEndianness(guid.Low):x16}{BinaryPrimitives.ReverseEndianness(guid.High):x16}");

        public void Dispose()
        {
            if (EcsWorld.IsCreated(_world)) _system.Detach(this);
        }
    }
}
