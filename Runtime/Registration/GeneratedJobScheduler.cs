using Unity.Entities;
using Unity.Jobs;
using Unity.Burst.Intrinsics;
using ECSave.Codec;
using ECSave.Dod.Jobs;
using ECSave.EcsGateway.Unmanaged;

namespace ECSave.Registration
{
    /// <summary>Public scheduling bridge used by generated adapters; Dod job types stay internal.</summary>
    public static class GeneratedJobScheduler
    {
        public static GeneratedCodec.BufferDecodeWork<TKernel> PrepareGeneratedBufferDecode<TKernel>(
            in SectionArgs args, out EntityQuery query)
            where TKernel : struct, GeneratedCodec.ISectionKernel =>
            new GeneratedCodec.BufferDecodeWork<TKernel>(
                PrepareBufferDecode<GeneratedCodec.KernelAdapter<TKernel>>(in args, out query));

        public static GeneratedCodec.ComponentDecodeWork<TKernel, TComponent> PrepareGeneratedComponentDecode<TKernel, TComponent>(
            in SectionArgs args, out EntityQuery query)
            where TKernel : struct, GeneratedCodec.ISectionKernel
            where TComponent : unmanaged, IComponentData =>
            new GeneratedCodec.ComponentDecodeWork<TKernel, TComponent>(
                PrepareComponentDecode<GeneratedCodec.KernelAdapter<TKernel>, TComponent>(in args, out query));

        public static bool TryPrepareGeneratedGroupedDecode(in SectionArgs args, GeneratedCodec.GeneratedTypeKind kind,
            out GeneratedGroupedDecodeWork work) => TryPrepareGroupedDecode(in args, (TypeKind)kind, out work);

        public static bool TryPrepareEncode(in SectionArgs args, out GeneratedEncodeWork work)
        {
            bool hasWork = EncodeSectionWork.TryPrepare(args.WorkArguments, out var section);
            work = new GeneratedEncodeWork(section);
            return hasWork;
        }

        internal static JobHandle ScheduleComponentDecode<TKernel, TComponent>(
            in SectionArgs args, JobHandle dependency)
            where TKernel : struct, ISectionKernel
            where TComponent : unmanaged, IComponentData =>
            ApplyValuesJob<TKernel, TComponent>.Schedule(args.WorkArguments, dependency);

        internal static JobHandle ScheduleBufferDecode<TKernel>(
            in SectionArgs args, JobHandle dependency)
            where TKernel : struct, ISectionKernel =>
            ApplyBufferValuesJob<TKernel>.Schedule(args.WorkArguments, dependency);

        internal static GeneratedBufferDecodeWork<TKernel> PrepareBufferDecode<TKernel>(
            in SectionArgs args, out EntityQuery query)
            where TKernel : struct, ISectionKernel
        {
            var processor = ApplyBufferValuesJob<TKernel>.Prepare(args.WorkArguments, out var ecs);
            query = ecs.Query;
            return new GeneratedBufferDecodeWork<TKernel>(processor, ecs.EntityType);
        }

        internal static GeneratedComponentDecodeWork<TKernel, TComponent> PrepareComponentDecode<TKernel, TComponent>(
            in SectionArgs args, out EntityQuery query)
            where TKernel : struct, ISectionKernel
            where TComponent : unmanaged, IComponentData
        {
            var processor = ApplyValuesJob<TKernel, TComponent>.Prepare(args.WorkArguments, out var ecs);
            query = ecs.Query;
            return new GeneratedComponentDecodeWork<TKernel, TComponent>(processor, ecs.EntityType);
        }

        public static GeneratedEnableBitsWork PrepareComponentEnableBits(in SectionArgs args, out EntityQuery query)
        {
            var processor = ApplyComponentEnableBitsJob.Prepare(args.WorkArguments, out var ecs);
            query = ecs.Query;
            return new GeneratedEnableBitsWork(processor, ecs.EntityType);
        }

        internal static bool TryPrepareGroupedDecode(in SectionArgs args, TypeKind kind, out GeneratedGroupedDecodeWork work)
        {
            bool hasWork = DecodeGroupedValuesWork.TryPrepare(args.WorkArguments, kind, out var section);
            work = new GeneratedGroupedDecodeWork(section);
            return hasWork;
        }
    }

    /// <summary>Prepared value ranges carried by a generated concrete encode job.</summary>
    public struct GeneratedEncodeWork
    {
        private EncodeSectionWork _section;

        internal GeneratedEncodeWork(EncodeSectionWork section) => _section = section;

        public void ExecuteGenerated<TKernel>() where TKernel : struct, GeneratedCodec.ISectionKernel =>
            Execute<GeneratedCodec.KernelAdapter<TKernel>>();

        internal void Execute<TKernel>() where TKernel : struct, ISectionKernel =>
            _section.Execute<TKernel>();
    }

    /// <summary>Prepared staging buffers carried by a generated Shared or Chunk Component decode job.</summary>
    public struct GeneratedGroupedDecodeWork
    {
        private DecodeGroupedValuesWork _section;

        internal GeneratedGroupedDecodeWork(DecodeGroupedValuesWork section) => _section = section;

        public void ExecuteGenerated<TKernel>() where TKernel : struct, GeneratedCodec.ISectionKernel =>
            Execute<GeneratedCodec.KernelAdapter<TKernel>>();

        internal void Execute<TKernel>() where TKernel : struct, ISectionKernel =>
            _section.Execute<TKernel>();
    }

    /// <summary>Prepared data carried by a generated concrete Buffer apply job.</summary>
    internal struct GeneratedBufferDecodeWork<TKernel> where TKernel : struct, ISectionKernel
    {
        private ApplyBufferValuesJob<TKernel> _processor;
        private EntityTypeHandle _entityType;

        internal GeneratedBufferDecodeWork(ApplyBufferValuesJob<TKernel> processor, EntityTypeHandle entityType)
        {
            _processor = processor;
            _entityType = entityType;
        }

        public void Execute(in ArchetypeChunk chunk, int chunkIndex, bool useEnabledMask, in v128 enabledMask)
        {
            var view = new ChunkView(in chunk, _entityType, useEnabledMask, in enabledMask);
            _processor.Process(in view, chunkIndex);
        }
    }

    /// <summary>Prepared data carried by a generated concrete Component apply job.</summary>
    internal struct GeneratedComponentDecodeWork<TKernel, TComponent>
        where TKernel : struct, ISectionKernel
        where TComponent : unmanaged, IComponentData
    {
        private ApplyValuesJob<TKernel, TComponent> _processor;
        private EntityTypeHandle _entityType;

        internal GeneratedComponentDecodeWork(ApplyValuesJob<TKernel, TComponent> processor, EntityTypeHandle entityType)
        {
            _processor = processor;
            _entityType = entityType;
        }

        public void Execute(in ArchetypeChunk chunk, int chunkIndex, bool useEnabledMask, in v128 enabledMask)
        {
            var view = new ChunkView(in chunk, _entityType, useEnabledMask, in enabledMask);
            _processor.Process(in view, chunkIndex);
        }
    }

    /// <summary>Prepared data for the separate Component enable bit job.</summary>
    public struct GeneratedEnableBitsWork
    {
        private ApplyComponentEnableBitsJob _processor;
        private EntityTypeHandle _entityType;

        internal GeneratedEnableBitsWork(ApplyComponentEnableBitsJob processor, EntityTypeHandle entityType)
        {
            _processor = processor;
            _entityType = entityType;
        }

        public void Execute(in ArchetypeChunk chunk, bool useEnabledMask, in v128 enabledMask)
        {
            var view = new ChunkView(in chunk, _entityType, useEnabledMask, in enabledMask);
            _processor.Process(in view);
        }
    }
}
