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

[assembly: RegisterGenericJobType(typeof(ChunkJob<ECSave.Dod.Jobs.ApplyComponentEnableBitsJob>))]

namespace ECSave.Dod.Jobs
{
    /// <summary>Applies enable bits separately from typed Component writes.</summary>
    internal unsafe struct ApplyComponentEnableBitsJob : IChunkProcessor
    {
        [ReadOnly] public NativeArray<byte> SourceBytes;
        public SectionEntry Section;
        public TypeDescriptor Type;
        [ReadOnly] public UnsafeHashMap<Entity, int>.ReadOnly TargetEntityIndices;
        public EnabledWriteHandle EnabledWrite;
        public ErrorWriter Errors;

        internal static ApplyComponentEnableBitsJob Prepare(in SectionWorkArguments args, out EcsApplyContext ecs)
        {
            var context = (DecodeContext*)args.Context;
            if (context == null ||
                args.TypeIndex != context->Type.TypeIndex ||
                context->Type.Kind != TypeKind.Component ||
                context->Source.Section.Kind != (ushort)SectionKind.Component ||
                (context->Type.Flags & TypeFlags.Enableable) == 0 ||
                !context->Source.Bytes.IsCreated ||
                !context->TargetEntityIndices.IsCreated)
                throw new ArgumentException("The decode context does not describe an enableable Component.", nameof(args));

            ecs = context->Ecs;
            return new ApplyComponentEnableBitsJob
            {
                SourceBytes = context->Source.Bytes,
                Section = context->Source.Section,
                Type = context->Type,
                TargetEntityIndices = context->TargetEntityIndices,
                EnabledWrite = context->Ecs.CreateEnabledWriteHandle(context->Type.TypeIndex),
                Errors = context->Errors,
            };

        }

        void IChunkProcessor.Process(in ChunkView chunk, int chunkIndex) => Process(in chunk);

        internal void Process(in ChunkView chunk)
        {
            var view = new DecodeSectionView { Bytes = SourceBytes, Section = Section };
            var entities = chunk.Entities;
            var rows = chunk.Rows();
            while (rows.MoveNext())
            {
                int chunkRow = rows.Current;
                if (!TargetEntityIndices.TryGetValue(entities[chunkRow], out int entityIndex) || entityIndex < 0)
                    continue;
                if (!view.TryFindRow(entityIndex, out int sourceRow))
                    continue;
                if (!view.TryGetEnabled(sourceRow, out bool enabled))
                {
                    Errors.Push(StoredErrorCode.ApplyError, Type.TypeIndex, itemIndex: sourceRow);
                    continue;
                }

                EnabledWrite.SetEnabled(in chunk, chunkRow, enabled);
            }
        }
    }
}
