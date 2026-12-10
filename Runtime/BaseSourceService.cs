#if ECSAVE_HAS_UNITASK && !ECSAVE_USE_AWAITABLE
using Cysharp.Threading.Tasks;
#endif
using System;
using System.Collections.Generic;
using System.Threading;
using ECSave.Application.Execution;
using ECSave.Application.BaseSource;
using ECSave.EcsGateway.Managed;
using Unity.Entities;
using UnityEngine;

namespace ECSave
{
    public interface IBaseSourceStreamingProvider
    {
#if ECSAVE_HAS_UNITASK && !ECSAVE_USE_AWAITABLE
        UniTask LoadAsync(IReadOnlyList<SubSceneLoadRequest> requests, CancellationToken cancellationToken);
#else
        Awaitable LoadAsync(IReadOnlyList<SubSceneLoadRequest> requests, CancellationToken cancellationToken);
#endif
    }

    public readonly struct SubSceneLoadRequest
    {
        public Unity.Entities.Hash128 SceneGuid { get; }
        public ulong InstanceKey { get; }
        public IReadOnlyList<int> Sections { get; }
        internal SubSceneLoadRequestOrigin Origin { get; }

        internal SubSceneLoadRequest(Unity.Entities.Hash128 sceneGuid, ulong instanceKey, IReadOnlyList<int> sections,
            SubSceneLoadRequestOrigin origin = null)
        {
            SceneGuid = sceneGuid;
            InstanceKey = instanceKey;
            Sections = sections;
            Origin = origin;
        }
    }

    public sealed class BaseSourceService
    {
        private readonly SaveSystemLifetime _lifetime;

        internal BaseSourceService(SaveSystemLifetime lifetime) => _lifetime = lifetime;

        internal IBaseSourceStreamingProvider StreamingProvider { get; private set; }

        public void SetStreamingProvider(IBaseSourceStreamingProvider provider)
        {
            _lifetime.RequireSnapshotWorld();
            if (_lifetime.BaseState == null) throw new InvalidOperationException("Base Source integration is disabled.");
            StreamingProvider = provider;
        }

        public void RegisterSubSceneInstance(Entity scene, ulong instanceKey)
        {
            _lifetime.RequireSubSceneRegistration();
            var recorder = _lifetime.BaseState ?? throw new InvalidOperationException("Base Source integration is disabled.");
            recorder.Scenes.Register(scene, instanceKey);
        }

        public Entity LoadPlacedSubScene(PlacedSubSceneInstance placement)
        {
            _lifetime.RequireSubSceneRegistration();
            var recorder = _lifetime.BaseState ?? throw new InvalidOperationException("Base Source integration is disabled.");
            if (placement == null) throw new ArgumentNullException(nameof(placement));
            ulong key = placement.InstanceKey;
            if (key == 0)
                throw new InvalidOperationException("Save the scene containing this SubScene placement in the Editor first.");
            var guid = placement.GetSceneGuid();
            if (recorder.Scenes.Find(guid, key, out _) != SubSceneLookup.Missing)
                throw new InvalidOperationException("The placed SubScene instance key is already in use.");
            return LoadRegisteredSubScene(recorder, guid, key);
        }

        public Entity LoadNewSubSceneInstance(Unity.Entities.Hash128 sceneGuid)
        {
            _lifetime.RequireTrackingMutation();
            var recorder = _lifetime.BaseState ?? throw new InvalidOperationException("Base Source integration is disabled.");
            if (!sceneGuid.IsValid) throw new ArgumentException("A valid SubScene GUID is required.", nameof(sceneGuid));
            return LoadRegisteredSubScene(recorder, sceneGuid, recorder.Scenes.AllocateKey(sceneGuid));
        }

#if ECSAVE_HAS_UNITASK && !ECSAVE_USE_AWAITABLE
        public UniTask<Entity> PrepareSubSceneAsync(SubSceneLoadRequest request, CancellationToken cancellationToken = default)
#else
        public Awaitable<Entity> PrepareSubSceneAsync(SubSceneLoadRequest request, CancellationToken cancellationToken = default)
#endif
        {
            var world = _lifetime.RequireSnapshotWorld();
            if (request.Origin == null)
                throw new ArgumentException("Use a request issued by the current Load operation.", nameof(request));
            var preparation = request.Origin.Active ??
                throw new InvalidOperationException("This SubScene load request is no longer active.");
            return preparation.PrepareAsync(world, request, cancellationToken);
        }

        private Entity LoadRegisteredSubScene(BaseStateRecorder recorder, Unity.Entities.Hash128 guid, ulong key)
        {
            var world = _lifetime.RequireSnapshotWorld();
            var scene = EcsBaseSource.LoadNewSceneInstance(world, guid);
            try
            {
                recorder.Scenes.Register(scene, key);
                EcsBaseSource.RequestSceneSections(world, scene);
                return scene;
            }
            catch
            {
                if (scene != Entity.Null) EcsBaseSource.DestroySceneInstance(world, scene);
                throw;
            }
        }

        public void RegisterPrefabInstance(Entity prefab, Entity instanceRoot, ulong instanceKey)
        {
            _lifetime.RequireTrackingMutation();
            var recorder = _lifetime.BaseState ?? throw new InvalidOperationException("Base Source integration is disabled.");
            recorder.RegisterPrefabInstance(_lifetime.Tracking, prefab, instanceRoot, instanceKey);
        }
    }
}
