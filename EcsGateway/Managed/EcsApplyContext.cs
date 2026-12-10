using Unity.Entities;
using Unity.Jobs;
using ECSave.EcsGateway.Unmanaged;

namespace ECSave.EcsGateway.Managed
{
    /// <summary>Encapsulates Unity ECS query and handle state for an apply job sequence.</summary>
    internal struct EcsApplyContext
    {
        private EntityManager _entityManager;
        private EntityQuery _query;
        private EntityTypeHandle _entityType;
        private ApplySection _section;

        internal EntityQuery Query => _query;
        internal EntityTypeHandle EntityType => _entityType;

        internal static EcsApplyContext Create(EntityManager entityManager, EntityQuery query,
            in ApplySection section)
        {
            if (!section.IsValid)
                throw new System.InvalidOperationException("An apply section is required.");

            return new EcsApplyContext
            {
                _entityManager = entityManager,
                _query = query,
                _entityType = entityManager.GetEntityTypeHandle(),
                _section = section,
            };
        }

        internal ComponentWriteHandle<T> CreateComponentWriteHandle<T>(int registeredTypeIndex)
            where T : unmanaged, IComponentData =>
            EcsTypes.CreateComponentWriteHandle<T>(_entityManager, in _section, registeredTypeIndex);

        internal BufferWriteHandle CreateBufferWriteHandle(int registeredTypeIndex) =>
            EcsTypes.CreateBufferWriteHandle(_entityManager, in _section, registeredTypeIndex);

        internal EnabledWriteHandle CreateEnabledWriteHandle(int registeredTypeIndex) =>
            EcsTypes.CreateEnabledWriteHandle(_entityManager, in _section, registeredTypeIndex);

        internal JobHandle ScheduleParallel<TProcessor>(TProcessor processor, JobHandle dependency)
            where TProcessor : struct, IChunkProcessor =>
            ChunkJob<TProcessor>.ScheduleParallel(_query, _entityType, processor, dependency);
    }
}
