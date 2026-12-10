using System;
using ECSave.EcsGateway.Unmanaged;
using Unity.Collections;
using Unity.Entities;
using Unity.Scenes;
using UnityEngine;
using Hash128 = Unity.Entities.Hash128;

namespace ECSave.EcsGateway.Managed
{
    internal enum BaseSourceSectionState : byte { Unloaded, Loading, Loaded, Unloading, Failed }

    internal enum BaseSourceMemberError : byte { None, SectionNotLoaded, MissingKey, DuplicateKey }

    internal readonly struct BaseSourceSection
    {
        internal readonly int Index;
        internal readonly BaseSourceSectionState State;
        internal readonly Entity Metadata;
        internal readonly Entity LoadMarker;

        internal BaseSourceSection(int index, BaseSourceSectionState state, Entity metadata, Entity loadMarker = default)
        {
            Index = index;
            State = state;
            Metadata = metadata;
            LoadMarker = loadMarker;
        }
    }

    internal readonly struct BaseSourceMember
    {
        internal readonly Entity Entity;
        internal readonly ulong Key;
        internal readonly int Section;

        internal BaseSourceMember(Entity entity, ulong key, int section)
        {
            Entity = entity;
            Key = key;
            Section = section;
        }
    }

    internal static class EcsBaseSource
    {
        internal static Hash128 GetAuthoredSceneGuid(GameObject source)
        {
            if (source == null || !source.TryGetComponent<SubScene>(out var subScene) || !subScene.SceneGUID.IsValid)
                throw new ArgumentException("The placement source must have a SubScene with a scene asset.", nameof(source));
            return subScene.SceneGUID;
        }

        internal static Entity LoadNewSceneInstance(World world, Hash128 guid) =>
            SceneSystem.LoadSceneAsync(world.Unmanaged, guid,
                new SceneSystem.LoadParameters { Flags = SceneLoadFlags.NewInstance | SceneLoadFlags.DisableAutoLoad });

        internal static void RequestSceneSections(World world, Entity scene) =>
            SceneSystem.LoadSceneAsync(world.Unmanaged, scene);

        internal static void DestroySceneInstance(World world, Entity scene) =>
            SceneSystem.UnloadScene(world.Unmanaged, scene, SceneSystem.UnloadParameters.DestroyMetaEntities);

        internal static bool HasFailedSceneHeader(World world, Entity scene) =>
            SceneSystem.GetSceneStreamingState(world.Unmanaged, scene) == SceneSystem.SceneStreamingState.FailedLoadingSceneHeader;

        internal static bool RequestSection(EntityManager manager, Entity section)
        {
            if (manager.HasComponent<RequestSceneLoaded>(section)) return false;
            manager.AddComponentData(section, default(RequestSceneLoaded));
            return true;
        }

        internal static void CancelSectionRequest(EntityManager manager, Entity section) =>
            manager.RemoveComponent<RequestSceneLoaded>(section);

        internal static bool IsSectionUnloaded(EntityManager manager, Entity section) =>
            !manager.Exists(section) || SceneSystem.GetSectionStreamingState(manager.WorldUnmanaged, section) ==
            SceneSystem.SectionStreamingState.Unloaded;

        internal static bool IsSectionLoaded(EntityManager manager, Entity section) =>
            manager.Exists(section) && SceneSystem.IsSectionLoaded(manager.WorldUnmanaged, section);

        internal static bool HasFailedSection(EntityManager manager, Entity section) =>
            !manager.Exists(section) || SceneSystem.GetSectionStreamingState(manager.WorldUnmanaged, section) ==
            SceneSystem.SectionStreamingState.FailedToLoad;

        internal static bool IsPrefab(EntityManager manager, Entity entity) => manager.HasComponent<Prefab>(entity);

        internal static NativeArray<Entity> ReadScenes(EntityManager manager, Allocator allocator)
        {
            using var query = manager.CreateEntityQuery(ComponentType.ReadOnly<SceneReference>());
            return query.ToEntityArray(allocator);
        }

        internal static bool TryGetSceneGuid(EntityManager manager, Entity scene, out Hash128 guid)
        {
            guid = default;
            if (!manager.Exists(scene) || !manager.HasComponent<SceneReference>(scene)) return false;
            guid = manager.GetComponentData<SceneReference>(scene).SceneGUID;
            return true;
        }

        internal static bool TryReadSections(EntityManager manager, Entity scene, NativeList<BaseSourceSection> sections)
        {
            sections.Clear();
            if (!manager.Exists(scene) || !manager.HasBuffer<ResolvedSectionEntity>(scene)) return false;

            var resolved = manager.GetBuffer<ResolvedSectionEntity>(scene, isReadOnly: true);
            if (resolved.Length == 0) return false;
            using var markers = manager.CreateEntityQuery(ComponentType.ReadOnly<SceneTag>(), ComponentType.ReadOnly<BaseSourceLoadMarker>());
            foreach (var entry in resolved)
            {
                var section = entry.SectionEntity;
                if (!manager.Exists(section) || !manager.HasComponent<SceneSectionData>(section))
                {
                    sections.Clear();
                    return false;
                }

                int index = manager.GetComponentData<SceneSectionData>(section).SubSectionIndex;
                if (index < 0)
                {
                    sections.Clear();
                    return false;
                }

                var state = SceneSystem.GetSectionStreamingState(manager.WorldUnmanaged, section) switch
                {
                    SceneSystem.SectionStreamingState.Loaded => BaseSourceSectionState.Loaded,
                    SceneSystem.SectionStreamingState.LoadRequested or SceneSystem.SectionStreamingState.Loading => BaseSourceSectionState.Loading,
                    SceneSystem.SectionStreamingState.UnloadRequested => BaseSourceSectionState.Unloading,
                    SceneSystem.SectionStreamingState.FailedToLoad => BaseSourceSectionState.Failed,
                    _ => BaseSourceSectionState.Unloaded,
                };
                Entity marker = Entity.Null;
                if (state == BaseSourceSectionState.Loaded)
                {
                    markers.SetSharedComponentFilter(new SceneTag { SceneEntity = section });
                    if (markers.CalculateEntityCount() == 1) marker = markers.GetSingletonEntity();
                }
                sections.Add(new BaseSourceSection(index, state, section, marker));
            }
            return true;
        }

        internal static BaseSourceMemberError ReadLoadedMembers(EntityManager manager,
            NativeArray<BaseSourceSection>.ReadOnly sections, NativeList<BaseSourceMember> members, out Entity invalidMember)
        {
            members.Clear();
            invalidMember = Entity.Null;
            using var builder = new EntityQueryBuilder(Allocator.Temp);
            using var query = builder.WithAll<SceneTag>().WithAny<ECSaveSourceKey, ECSaveSourceKeyMissing>()
                .WithNone<ChunkHeader>().WithOptions(EntityQueryOptions.IncludePrefab | EntityQueryOptions.IncludeDisabledEntities)
                .Build(manager);
            using var keys = new NativeHashSet<ulong>(16, Allocator.Temp);
            using var validated = new NativeList<BaseSourceMember>(Allocator.Temp);

            foreach (var section in sections)
            {
                if (section.State != BaseSourceSectionState.Loaded || !manager.Exists(section.Metadata))
                    return BaseSourceMemberError.SectionNotLoaded;
                query.SetSharedComponentFilter(new SceneTag { SceneEntity = section.Metadata });
                using var entities = query.ToEntityArray(Allocator.Temp);
                foreach (var entity in entities)
                {
                    if (!manager.HasComponent<ECSaveSourceKey>(entity))
                    {
                        invalidMember = entity;
                        return BaseSourceMemberError.MissingKey;
                    }

                    ulong key = manager.GetComponentData<ECSaveSourceKey>(entity).Value;
                    if (!keys.Add(key))
                    {
                        invalidMember = entity;
                        return BaseSourceMemberError.DuplicateKey;
                    }
                    validated.Add(new BaseSourceMember(entity, key, section.Index));
                }
            }

            members.AddRange(validated.AsArray());
            return BaseSourceMemberError.None;
        }
    }
}
