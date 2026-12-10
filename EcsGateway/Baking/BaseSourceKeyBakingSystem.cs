#if UNITY_EDITOR
using System.Collections.Generic;
using ECSave.EcsGateway.Unmanaged;
using Unity.Collections;
using Unity.Entities;
using UnityEditor;
using UnityEngine;

namespace ECSave.Baking
{
    [WorldSystemFilter(WorldSystemFilterFlags.BakingSystem)]
    [UpdateInGroup(typeof(PostBakingSystemGroup))]
    internal sealed partial class BaseSourceKeyBakingSystem : SystemBase
    {
        private EntityQuery _unkeyedEntities;

        protected override void OnCreate()
        {
            using var builder = new EntityQueryBuilder(Allocator.Temp);
            _unkeyedEntities = builder.WithAll<EntityGuid>().WithNone<ECSaveSourceKey, BakingOnlyEntity>()
                .WithOptions(EntityQueryOptions.IncludePrefab | EntityQueryOptions.IncludeDisabledEntities)
                .Build(EntityManager);
            RequireForUpdate(_unkeyedEntities);
        }

        protected override void OnUpdate()
        {
            var manager = EntityManager;
            using var entities = _unkeyedEntities.ToEntityArray(Allocator.Temp);
            var primaryEntities = new List<Entity>(entities.Length);
            var authoringObjects = new List<Object>(entities.Length);
            foreach (var entity in entities)
            {
                var authoringObject = manager.GetComponentData<EntityGuid>(entity).Serial == 0
                    ? manager.Debug.GetAuthoringObjectForEntity(entity) : null;
                if (authoringObject == null)
                {
                    manager.AddComponent<ECSaveSourceKeyMissing>(entity);
                    continue;
                }
                primaryEntities.Add(entity);
                authoringObjects.Add(authoringObject);
            }

            var authoringIds = new GlobalObjectId[authoringObjects.Count];
            GlobalObjectId.GetGlobalObjectIdsSlow(authoringObjects.ToArray(), authoringIds);
            for (int index = 0; index < authoringIds.Length; index++)
            {
                var authoringId = authoringIds[index];
                var entity = primaryEntities[index];
                if (!BaseSourceBakingIdentity.IsPersistent(authoringId))
                {
                    manager.AddComponent<ECSaveSourceKeyMissing>(entity);
                    continue;
                }
                manager.AddComponentData(entity, new ECSaveSourceKey { Value = BaseSourceBakingIdentity.ForPrimaryEntity(authoringId) });
                if (manager.HasComponent<ECSaveSourceKeyMissing>(entity))
                    manager.RemoveComponent<ECSaveSourceKeyMissing>(entity);
            }
        }
    }
}
#endif
