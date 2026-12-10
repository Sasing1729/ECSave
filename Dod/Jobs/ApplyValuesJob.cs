using System;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using Unity.Jobs;
using ECSave;
using ECSave.Dod.Store;
using ECSave.Dod.Validation;
using ECSave.EcsGateway.Managed;
using ECSave.EcsGateway.Unmanaged;
using ECSave.Codec;
using ECSave.Codec.Store;

namespace ECSave.Dod.Jobs
{
    /// <summary>Applies one registered Component type from its canonical section rows.</summary>
    internal unsafe struct ApplyValuesJob<TKernel, TComponent> : IChunkProcessor
        where TKernel : struct, ISectionKernel
        where TComponent : unmanaged, IComponentData
    {
        [ReadOnly] public NativeArray<byte> SourceBytes;
        public SectionEntry Section;
        public TypeDescriptor Type;
        [ReadOnly] public NativeArray<EntityRefDescriptor>.ReadOnly References;
        [ReadOnly] public UnsafeHashMap<Entity, int>.ReadOnly TargetEntityIndices;
        [ReadOnly] public EntityRefTable ReferenceTargets;
        public TKernel Kernel;
        public ComponentWriteHandle<TComponent> ComponentWrite;
        public FixedValueRepairPolicy RepairMode;
        public RepairWriter Repairs;
        public ErrorWriter Errors;
        public EntityRefWarningWriter ReferenceWarnings;

        public static JobHandle Schedule(in SectionWorkArguments args, JobHandle dependency)
        {
            var processor = Prepare(in args, out var ecs);
            var valueHandle = ecs.ScheduleParallel(processor, dependency);
            if ((processor.Type.Flags & TypeFlags.Enableable) == 0) return valueHandle;
            try
            {
                var enableBits = ApplyComponentEnableBitsJob.Prepare(in args, out _);
                return ecs.ScheduleParallel(enableBits, valueHandle);
            }
            catch
            {
                valueHandle.Complete();
                throw;
            }
        }

        internal static ApplyValuesJob<TKernel, TComponent> Prepare(in SectionWorkArguments args, out EcsApplyContext ecs)
        {
            if (args.Context == null)
                throw new ArgumentException("A DecodeContext is required.", nameof(args));

            var context = (DecodeContext*)args.Context;
            if (args.TypeIndex != context->Type.TypeIndex ||
                context->Type.Kind != TypeKind.Component ||
                context->Source.Section.Kind != (ushort)SectionKind.Component ||
                context->Type.RuntimeSize != UnsafeUtility.SizeOf<TComponent>() ||
                !context->Source.Bytes.IsCreated ||
                !context->References.IsCreated ||
                !context->TargetEntityIndices.IsCreated ||
                !context->ReferenceTargets.RuntimeEntities.IsCreated ||
                !context->ReferenceTargets.Exists.IsCreated)
                throw new ArgumentException("The decode context does not describe this Component job.", nameof(args));

            ecs = context->Ecs;
            return new ApplyValuesJob<TKernel, TComponent>
            {
                SourceBytes = context->Source.Bytes,
                Section = context->Source.Section,
                Type = context->Type,
                References = context->References,
                TargetEntityIndices = context->TargetEntityIndices,
                ReferenceTargets = context->ReferenceTargets,
                Kernel = default,
                ComponentWrite = context->Ecs.CreateComponentWriteHandle<TComponent>(args.TypeIndex),
                RepairMode = context->RepairMode,
                Repairs = context->Repairs,
                Errors = context->Errors,
                ReferenceWarnings = context->ReferenceWarnings,
            };

        }

        void IChunkProcessor.Process(in ChunkView chunk, int chunkIndex) => Process(in chunk, chunkIndex);

        internal void Process(in ChunkView chunk, int chunkIndex)
        {
            var view = new DecodeSectionView
            {
                Bytes = SourceBytes,
                Section = Section,
            };
            var entities = chunk.Entities;
            TComponent* destinationRows = ComponentWrite.GetPointer(in chunk);
            var rows = chunk.Rows();
            while (rows.MoveNext())
            {
                int chunkRow = rows.Current;
                if (!TargetEntityIndices.TryGetValue(entities[chunkRow], out int entityIndex) || entityIndex < 0)
                    continue;
                if (!view.TryFindRow(entityIndex, out int sourceRow))
                    continue;

                if (!view.TryGetComponentRow(sourceRow, out byte* source))
                {
                    Errors.Push(StoredErrorCode.ApplyError, Type.TypeIndex, itemIndex: sourceRow);
                    continue;
                }

                if (!ApplyRowDecoder.DecodeAndResolve(ref Kernel, source,
                        (byte*)(destinationRows + chunkRow), Type, sourceRow, entityIndex,
                        References, ReferenceTargets, RepairMode, ref Repairs, ref Errors,
                        ref ReferenceWarnings))
                    continue;
            }
        }
    }
}
