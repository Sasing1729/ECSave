#if ECSAVE_HAS_UNITASK && !ECSAVE_USE_AWAITABLE
using Cysharp.Threading.Tasks;
#endif
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using ECSave.EcsGateway.Managed;
using Unity.Collections;
using Unity.Entities;
using UnityEngine;

namespace ECSave.Application.BaseSource
{
    internal sealed class SubSceneLoadRequestOrigin
    {
        internal SubSceneLoadPreparation Active { get; set; }
    }

    internal sealed class SubSceneLoadPreparation
    {
        private readonly World _world;
        private readonly EntityManager _manager;
        private readonly SubSceneInstances _instances;
        private readonly CancellationToken _operationCancellation;
        private readonly HashSet<Entity> _newScenes = new();
        private readonly Dictionary<Entity, (Entity Scene, int Number)> _addedRequests = new();
        internal SubSceneLoadRequestOrigin Origin { get; }

        internal SubSceneLoadPreparation(World world, SubSceneInstances instances, CancellationToken operationCancellation)
        {
            _world = world;
            _manager = EcsWorld.GetEntityManager(world);
            _instances = instances;
            _operationCancellation = operationCancellation;
            Origin = new SubSceneLoadRequestOrigin { Active = this };
        }

        internal bool HasChanges => _newScenes.Count != 0 || _addedRequests.Count != 0;

        internal void Close() => Origin.Active = null;

#if ECSAVE_HAS_UNITASK && !ECSAVE_USE_AWAITABLE
        internal async UniTask<Entity> PrepareAsync(World world, SubSceneLoadRequest request, CancellationToken cancellation)
#else
        internal async Awaitable<Entity> PrepareAsync(World world, SubSceneLoadRequest request, CancellationToken cancellation)
#endif
        {
            if (!ReferenceEquals(world, _world))
                throw new ArgumentException("The request belongs to another World.", nameof(request));
            RequireOpen(cancellation);
            var lookup = _instances.Find(request.SceneGuid, request.InstanceKey, out var scene);
            if (lookup == SubSceneLookup.Ambiguous)
                throw new InvalidOperationException($"SubScene {request.SceneGuid}, instance {request.InstanceKey}, is ambiguous.");
            if (lookup == SubSceneLookup.Missing)
            {
                scene = EcsBaseSource.LoadNewSceneInstance(_world, request.SceneGuid);
                if (scene == Entity.Null) throw new InvalidOperationException($"Cannot create SubScene {request.SceneGuid}.");
                _newScenes.Add(scene);
                if (request.InstanceKey != 0) _instances.Register(scene, request.InstanceKey);
            }

            var targets = FindSections(scene, request.Sections);
            while (targets == null)
            {
                if (!EcsStructural.EntityExists(_manager, scene) || EcsBaseSource.HasFailedSceneHeader(_world, scene))
                    throw new InvalidOperationException($"Cannot resolve sections of SubScene {request.SceneGuid}.");
                await AsyncExecution.NextFrameAsync(cancellation);
                RequireOpen(cancellation);
                targets = FindSections(scene, request.Sections);
            }

            foreach (var (entity, index) in targets)
                if (EcsBaseSource.RequestSection(_manager, entity) && !_newScenes.Contains(scene))
                    _addedRequests.Add(entity, (scene, index));
            while (!targets.All(target => EcsBaseSource.IsSectionLoaded(_manager, target.Entity)))
            {
                if (targets.Any(target => EcsBaseSource.HasFailedSection(_manager, target.Entity)))
                    throw new InvalidOperationException($"A requested section of SubScene {request.SceneGuid} failed to load.");
                await AsyncExecution.NextFrameAsync(cancellation);
                RequireOpen(cancellation);
            }

            return scene;
        }

        private void RequireOpen(CancellationToken cancellation)
        {
            if (Origin.Active == null || !EcsWorld.IsCreated(_world))
                throw new InvalidOperationException("This SubScene load request is no longer active.");
            cancellation.ThrowIfCancellationRequested();
            _operationCancellation.ThrowIfCancellationRequested();
        }

        private List<(Entity Entity, int Index)> FindSections(Entity scene, IReadOnlyList<int> requested)
        {
            using var sections = new NativeList<BaseSourceSection>(Allocator.Temp);
            if (!EcsBaseSource.TryReadSections(_manager, scene, sections)) return null;
            var remaining = new HashSet<int>(requested) { 0 };
            var targets = new List<(Entity, int)>(remaining.Count);
            foreach (var section in sections)
                if (remaining.Remove(section.Index)) targets.Add((section.Metadata, section.Index));
            if (remaining.Count != 0) throw new InvalidOperationException($"SubScene section {remaining.Min()} is missing.");
            targets.Sort((left, right) => left.Item2.CompareTo(right.Item2));
            return targets;
        }

#if ECSAVE_HAS_UNITASK && !ECSAVE_USE_AWAITABLE
        internal async UniTask<string> RollbackAsync()
#else
        internal async Awaitable<string> RollbackAsync()
#endif
        {
            Close();
            if (!EcsWorld.IsCreated(_world)) return null;
            long deadline = Stopwatch.GetTimestamp() + 5 * Stopwatch.Frequency;
            var errors = new List<string>();
            foreach (var scene in _newScenes)
            {
                try
                {
                    if (EcsStructural.EntityExists(_manager, scene))
                        EcsBaseSource.DestroySceneInstance(_world, scene);
                }
                catch (Exception error) { errors.Add(error.Message); }
            }

            var sections = _addedRequests.Where(pair => pair.Value.Number != 0).Select(pair => pair.Key).ToArray();
            CancelRequests(sections, errors);
            if (!await WaitUntilUnloaded(sections, deadline))
                errors.Add("Timed out waiting for additional SubScene sections to unload.");
            if (!EcsWorld.IsCreated(_world)) return null;

            var roots = new List<Entity>();
            using (var metadata = new NativeList<BaseSourceSection>(Allocator.Temp))
            {
                foreach (var pair in _addedRequests)
                {
                    if (pair.Value.Number != 0 || !EcsStructural.EntityExists(_manager, pair.Key)) continue;
                    if (HasOtherSectionUsers(pair.Value.Scene, metadata))
                        errors.Add("Section 0 is still used by another section and could not be unloaded.");
                    else roots.Add(pair.Key);
                }
            }
            CancelRequests(roots, errors);
            if (!await WaitUntilUnloaded(roots, deadline))
                errors.Add("Timed out waiting for SubScene section 0 to unload.");
            if (!await WaitUntil(() => !_newScenes.Any(scene => EcsStructural.EntityExists(_manager, scene)), deadline))
                errors.Add("Timed out waiting for newly created SubScene entities to be removed.");
            return errors.Count == 0 ? null : string.Join(" ", errors);
        }

        private bool HasOtherSectionUsers(Entity scene, NativeList<BaseSourceSection> metadata)
        {
            if (!EcsBaseSource.TryReadSections(_manager, scene, metadata)) return true;
            foreach (var section in metadata)
                if (section.Index != 0 && section.State != BaseSourceSectionState.Unloaded) return true;
            return false;
        }

        private void CancelRequests(IEnumerable<Entity> sections, List<string> errors)
        {
            foreach (var section in sections)
            {
                try
                {
                    if (EcsStructural.EntityExists(_manager, section))
                        EcsBaseSource.CancelSectionRequest(_manager, section);
                }
                catch (Exception error) { errors.Add(error.Message); }
            }
        }

#if ECSAVE_HAS_UNITASK && !ECSAVE_USE_AWAITABLE
        private UniTask<bool> WaitUntilUnloaded(IEnumerable<Entity> sections, long deadline) =>
#else
        private Awaitable<bool> WaitUntilUnloaded(IEnumerable<Entity> sections, long deadline) =>
#endif
            WaitUntil(() => sections.All(section => EcsBaseSource.IsSectionUnloaded(_manager, section)), deadline);

#if ECSAVE_HAS_UNITASK && !ECSAVE_USE_AWAITABLE
        private async UniTask<bool> WaitUntil(Func<bool> finished, long deadline)
#else
        private async Awaitable<bool> WaitUntil(Func<bool> finished, long deadline)
#endif
        {
            while (EcsWorld.IsCreated(_world) && !finished())
            {
                if (Stopwatch.GetTimestamp() >= deadline) return false;
                await AsyncExecution.NextFrameAsync();
            }
            return true;
        }
    }
}
