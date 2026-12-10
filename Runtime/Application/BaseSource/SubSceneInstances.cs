using System;
using System.Collections.Generic;
using ECSave.EcsGateway.Managed;
using Unity.Collections;
using Unity.Entities;

namespace ECSave.Application.BaseSource
{
    internal sealed class SubSceneInstances
    {
        private readonly EntityManager _manager;
        private readonly Dictionary<Entity, ulong> _registered = new();
        private readonly HashSet<Entity> _recorded = new();

        internal SubSceneInstances(EntityManager manager) => _manager = manager;

        internal void Register(Entity scene, ulong instanceKey)
        {
            if (instanceKey == 0) throw new ArgumentException("The instance key must be nonzero.", nameof(instanceKey));
            if (!EcsBaseSource.TryGetSceneGuid(_manager, scene, out var guid))
                throw new ArgumentException("The entity must identify a SubScene in the current World.", nameof(scene));
            if (_registered.TryGetValue(scene, out ulong previous) && previous == instanceKey) return;
            RemoveDestroyedScenes();
            if (_recorded.Contains(scene))
                throw new InvalidOperationException("A recorded SubScene cannot change its instance key.");
            if (Find(guid, instanceKey, out _) != SubSceneLookup.Missing)
                throw new InvalidOperationException("The SubScene instance key is already in use.");
            _registered[scene] = instanceKey;
        }

        internal void MarkRecorded(Entity scene) => _recorded.Add(scene);

        internal ulong AllocateKey(Hash128 guid)
        {
            ulong key;
            do { key = BitConverter.ToUInt64(Guid.NewGuid().ToByteArray(), 0); }
            while (key == 0 || Find(guid, key, out _) != SubSceneLookup.Missing);
            return key;
        }

        internal ulong KeyOf(Entity scene) => _registered.TryGetValue(scene, out ulong key) ? key : 0;

        internal SubSceneLookup Find(Hash128 guid, ulong instanceKey, out Entity scene)
        {
            scene = Entity.Null;
            using var scenes = EcsBaseSource.ReadScenes(_manager, Allocator.Temp);
            foreach (var candidate in scenes)
            {
                if (!EcsBaseSource.TryGetSceneGuid(_manager, candidate, out var candidateGuid) || candidateGuid != guid)
                    continue;
                if (KeyOf(candidate) != instanceKey) continue;
                if (scene != Entity.Null)
                {
                    scene = Entity.Null;
                    return SubSceneLookup.Ambiguous;
                }
                scene = candidate;
            }
            return scene == Entity.Null ? SubSceneLookup.Missing : SubSceneLookup.Found;
        }

        internal void RemoveDestroyedScenes()
        {
            _recorded.RemoveWhere(scene => !EcsBaseSource.TryGetSceneGuid(_manager, scene, out _));
            var destroyed = new List<Entity>();
            foreach (var scene in _registered.Keys)
                if (!EcsBaseSource.TryGetSceneGuid(_manager, scene, out _)) destroyed.Add(scene);
            foreach (var scene in destroyed) _registered.Remove(scene);
        }
    }

    internal enum SubSceneLookup : byte { Missing, Found, Ambiguous }
}
