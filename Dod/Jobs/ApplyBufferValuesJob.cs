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
    /// <summary>Applies one registered Buffer type using its dynamic write handle.</summary>
    internal unsafe struct ApplyBufferValuesJob<TKernel> : IChunkProcessor
        where TKernel : struct, ISectionKernel
    {
        [ReadOnly] public NativeArray<byte> SourceBytes;
        [ReadOnly] public NativeArray<int> BufferElementOffsets;
        public SectionEntry Section;
        public TypeDescriptor Type;
        [ReadOnly] public NativeArray<EntityRefDescriptor>.ReadOnly References;
        [ReadOnly] public UnsafeHashMap<Entity, int>.ReadOnly TargetEntityIndices;
        [ReadOnly] public EntityRefTable ReferenceTargets;
        public TKernel Kernel;
        public BufferWriteHandle BufferWrite;
        public FixedValueRepairPolicy RepairMode;
        public RepairWriter Repairs;
        public ErrorWriter Errors;
        public EntityRefWarningWriter ReferenceWarnings;

        public static JobHandle Schedule(in SectionWorkArguments args, JobHandle dependency)
        {
            var processor = Prepare(in args, out var ecs);
            return ecs.ScheduleParallel(processor, dependency);
        }

        internal static ApplyBufferValuesJob<TKernel> Prepare(in SectionWorkArguments args, out EcsApplyContext ecs)
        {
            if (args.Context == null)
                throw new ArgumentException("A DecodeContext is required.", nameof(args));

            var context = (DecodeContext*)args.Context;
            if (args.TypeIndex != context->Type.TypeIndex ||
                context->Type.Kind != TypeKind.Buffer ||
                context->Source.Section.Kind != (ushort)SectionKind.Buffer ||
                context->Type.RuntimeSize <= 0 ||
                !context->Source.Bytes.IsCreated ||
                !context->Source.BufferElementOffsets.IsCreated ||
                context->Source.Section.Count >= int.MaxValue ||
                context->Source.BufferElementOffsets.Length != (int)context->Source.Section.Count + 1 ||
                !context->References.IsCreated ||
                !context->TargetEntityIndices.IsCreated ||
                !context->ReferenceTargets.RuntimeEntities.IsCreated ||
                !context->ReferenceTargets.Exists.IsCreated)
                throw new ArgumentException("The decode context does not describe this Buffer job.", nameof(args));

            ecs = context->Ecs;
            return new ApplyBufferValuesJob<TKernel>
            {
                SourceBytes = context->Source.Bytes,
                BufferElementOffsets = context->Source.BufferElementOffsets,
                Section = context->Source.Section,
                Type = context->Type,
                References = context->References,
                TargetEntityIndices = context->TargetEntityIndices,
                ReferenceTargets = context->ReferenceTargets,
                Kernel = default,
                BufferWrite = context->Ecs.CreateBufferWriteHandle(args.TypeIndex),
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
                BufferElementOffsets = BufferElementOffsets,
            };
            var entities = chunk.Entities;
            var rows = chunk.Rows();
            while (rows.MoveNext())
            {
                int chunkRow = rows.Current;
                if (!TargetEntityIndices.TryGetValue(entities[chunkRow], out int entityIndex) || entityIndex < 0)
                    continue;
                if (!view.TryFindRow(entityIndex, out int sourceRow))
                    continue;

                if (!view.TryGetBufferRange(sourceRow, out int firstElement, out int elementCount))
                {
                    Errors.Push(StoredErrorCode.ApplyError, Type.TypeIndex, itemIndex: sourceRow);
                    continue;
                }

                BufferWrite.ResizeUninitialized(in chunk, chunkRow, elementCount);
                void* destination = BufferWrite.GetPointerAndLength(in chunk, chunkRow, out int actualLength);
                if (actualLength != elementCount || (elementCount > 0 && destination == null))
                {
                    Errors.Push(StoredErrorCode.ApplyError, Type.TypeIndex, itemIndex: sourceRow,
                        detail: ((long)elementCount << 32) | (uint)actualLength);
                    continue;
                }

                for (int element = 0; element < elementCount; element++)
                {
                    int flatElementIndex = firstElement + element;
                    if (!view.TryGetBufferElement(flatElementIndex, out byte* source))
                    {
                        Errors.Push(StoredErrorCode.ApplyError, Type.TypeIndex, itemIndex: flatElementIndex);
                        break;
                    }

                    byte* destinationElement = (byte*)destination + (long)element * Type.RuntimeSize;
                    if (!ApplyRowDecoder.DecodeAndResolve(ref Kernel, source, destinationElement, Type,
                            sectionRow: flatElementIndex, sourceEntityIndex: entityIndex,
                            References, ReferenceTargets, RepairMode, ref Repairs, ref Errors,
                            ref ReferenceWarnings))
                        break;
                }

                if ((Type.Flags & TypeFlags.Enableable) != 0)
                {
                    if (!view.TryGetEnabled(sourceRow, out bool enabled))
                        Errors.Push(StoredErrorCode.ApplyError, Type.TypeIndex, itemIndex: sourceRow);
                    else
                        BufferWrite.SetEnabled(in chunk, chunkRow, enabled);
                }
            }
        }
    }
}
