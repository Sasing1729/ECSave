using ECSave.Codec;
using ECSave.Codec.Store;
using ECSave.Dod.Store;
using ECSave.EcsGateway.Unmanaged;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;

[assembly: RegisterGenericJobType(typeof(ChunkJob<ECSave.Dod.Jobs.CaptureScheduledValues.CaptureRows>))]

namespace ECSave.Dod.Jobs
{
    internal static class CaptureScheduledValues
    {
        internal static JobHandle Schedule(EntityQuery query, EntityTypeHandle entityType, TypeAccess access,
            in TypeDescriptor type, int alignment, int slot, bool checkTargetPresence, ScheduledValueSnapshot output,
            ErrorWriter errors, JobHandle dependency)
        {
            var prepare = new PrepareSection
            {
                Layouts = output.Types, Entities = output.Entities, Values = output.Values, BufferRanges = output.BufferRanges,
                EnableStates = output.EnableStates,
                TypeIndex = type.TypeIndex, Kind = type.Kind, Stride = type.RuntimeSize, Alignment = alignment,
                Slot = slot, Errors = errors,
            }.Schedule(dependency);
            try
            {
                return ChunkJob<CaptureRows>.ScheduleOrdered(query, entityType, new CaptureRows
                {
                    Output = output, Access = access, Slot = slot, Stride = type.RuntimeSize,
                    CheckTargetPresence = checkTargetPresence, Errors = errors,
                }, prepare);
            }
            catch
            {
                prepare.Complete();
                throw;
            }
        }

        [BurstCompile]
        private struct PrepareSection : IJob
        {
            public NativeArray<TypeSnapshot> Layouts;
            [ReadOnly] public NativeList<Entity> Entities;
            public NativeList<byte> Values;
            [ReadOnly] public NativeList<int2> BufferRanges;
            [ReadOnly] public NativeList<bool> EnableStates;
            public int Slot, TypeIndex, Stride, Alignment;
            public TypeKind Kind;
            public ErrorWriter Errors;

            public void Execute()
            {
                int end = Values.Length;
                if (!SnapshotValueRange.TryReserve(ref end, 1, Stride, Alignment, out int start, out _))
                {
                    Layouts[Slot] = default;
                    Errors.Push(StoredErrorCode.LimitExceeded, TypeIndex);
                    return;
                }
                if (start != Values.Length) Values.ResizeUninitialized(start);
                Layouts[Slot] = new TypeSnapshot
                {
                    Kind = Kind, TypeIndex = TypeIndex, EntityOffset = Entities.Length, ValueByteOffset = start,
                    BufferElementByteOffset = start, BufferRangeOffset = BufferRanges.Length,
                    EnableStateOffset = EnableStates.Length,
                };
            }
        }

        internal unsafe struct CaptureRows : IChunkProcessor
        {
            public ScheduledValueSnapshot Output;
            public TypeAccess Access;
            public int Slot, Stride;
            public bool CheckTargetPresence;
            public ErrorWriter Errors;

            public void Process(in ChunkView chunk, int chunkIndex)
            {
                var layout = Output.Types[Slot];
                if (layout.Kind is not (TypeKind.Component or TypeKind.Buffer)) return;
                if (CheckTargetPresence && !chunk.Has(ref Access)) return;
                bool buffer = layout.Kind == TypeKind.Buffer;
                var rows = chunk.Rows();
                var entities = chunk.Entities;
                byte* component = !buffer && Stride != 0 ? (byte*)chunk.GetComponentDataPtrRO(ref Access) : null;
                while (rows.MoveNext())
                {
                    int row = rows.Current;
                    int count = 1;
                    byte* source = buffer
                        ? (byte*)chunk.GetBufferDataPtrRO(ref Access, row, out count)
                        : component + (long)row * Stride;
                    int end = Output.Values.Length;
                    if (!SnapshotValueRange.TryReserve(ref end, count, Stride, 1, out int start, out int bytes))
                    {
                        Errors.Push(StoredErrorCode.LimitExceeded, layout.TypeIndex, itemIndex: chunkIndex);
                        break;
                    }
                    if (bytes != 0)
                    {
                        Output.Values.ResizeUninitialized(end);
                        UnsafeUtility.MemCpy((byte*)Output.Values.AsArray().GetUnsafePtr() + start, source, bytes);
                    }
                    if (buffer)
                    {
                        Output.BufferRanges.Add(new int2(layout.ValueCount, count));
                        layout.BufferElementByteLength += bytes;
                    }
                    else layout.ValueByteLength += bytes;
                    layout.ValueCount += count;
                    Output.Entities.Add(entities[row]);
                    if (Access.IsEnableable)
                    {
                        Output.EnableStates.Add(chunk.IsEnabled(ref Access, row));
                        layout.EnableStateCount++;
                    }
                    layout.EntityCount++;
                }
                Output.Types[Slot] = layout;
            }
        }
    }
}
