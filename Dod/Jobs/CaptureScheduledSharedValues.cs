using ECSave.Codec;
using ECSave.Dod.Store;
using ECSave.EcsGateway.Unmanaged;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using Unity.Jobs;

[assembly: RegisterGenericJobType(typeof(ChunkJob<ECSave.Dod.Jobs.CaptureScheduledSharedValues.CaptureRows>))]

namespace ECSave.Dod.Jobs
{
    internal static class CaptureScheduledSharedValues
    {
        internal static JobHandle Schedule(EntityQuery query, EntityTypeHandle entityType,
            DynamicSharedComponentTypeHandle sharedType, int typeIndex, int stride, int alignment, int slot, ScheduledValueSnapshot output,
            NativeHashMap<int, int> valueIdsBySharedIndex, ErrorWriter errors, JobHandle dependency)
        {
            var prepare = new PrepareSection
            {
                Types = output.Types, Entities = output.Entities, Values = output.Values,
                SharedValueIds = output.SharedValueIds, ValueIdsBySharedIndex = valueIdsBySharedIndex,
                Slot = slot, TypeIndex = typeIndex, Stride = stride, Alignment = alignment, Errors = errors,
            }.Schedule(dependency);
            try
            {
                return ChunkJob<CaptureRows>.ScheduleOrdered(query, entityType, new CaptureRows
                {
                    Types = output.Types, Entities = output.Entities, Values = output.Values,
                    SharedValueIds = output.SharedValueIds, ValueIdsBySharedIndex = valueIdsBySharedIndex,
                    SharedType = sharedType, Slot = slot, Stride = stride, Errors = errors,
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
            public NativeArray<TypeSnapshot> Types;
            [ReadOnly] public NativeList<Entity> Entities;
            public NativeList<byte> Values;
            [ReadOnly] public NativeList<int> SharedValueIds;
            public NativeHashMap<int, int> ValueIdsBySharedIndex;
            public int Slot, TypeIndex, Stride, Alignment;
            public ErrorWriter Errors;

            public void Execute()
            {
                ValueIdsBySharedIndex.Clear();
                int end = Values.Length;
                if (!SnapshotValueRange.TryReserve(ref end, 1, Stride, Alignment, out int start, out _))
                {
                    Types[Slot] = default;
                    Errors.Push(StoredErrorCode.LimitExceeded, TypeIndex);
                    return;
                }
                if (start != Values.Length) Values.ResizeUninitialized(start);
                Types[Slot] = new TypeSnapshot
                {
                    TypeIndex = TypeIndex, Kind = TypeKind.SharedComponent, EntityOffset = Entities.Length,
                    ValueByteOffset = start, SharedValueIdOffset = SharedValueIds.Length,
                };
            }
        }

        internal unsafe struct CaptureRows : IChunkProcessor
        {
            public NativeArray<TypeSnapshot> Types;
            public NativeList<Entity> Entities;
            public NativeList<byte> Values;
            public NativeList<int> SharedValueIds;
            public NativeHashMap<int, int> ValueIdsBySharedIndex;
            [ReadOnly] public DynamicSharedComponentTypeHandle SharedType;
            public int Slot, Stride;
            public ErrorWriter Errors;

            public void Process(in ChunkView chunk, int chunkIndex)
            {
                var rows = chunk.Rows();
                if (!rows.MoveNext()) return;
                int sharedIndex = chunk.GetSharedComponentIndex(ref SharedType);
                if (sharedIndex == -1) return;

                var layout = Types[Slot];
                if (layout.Kind != TypeKind.SharedComponent) return;
                if (!ValueIdsBySharedIndex.TryGetValue(sharedIndex, out int valueId))
                {
                    valueId = layout.SharedValueCount;
                    int end = Values.Length;
                    if (!SnapshotValueRange.TryReserve(ref end, 1, Stride, 1, out int start, out int bytes))
                    {
                        Errors.Push(StoredErrorCode.LimitExceeded, layout.TypeIndex, itemIndex: chunkIndex);
                        return;
                    }
                    void* source = bytes == 0 ? null : chunk.GetSharedComponentDataPtrRO(ref SharedType);
                    if (bytes != 0 && source == null)
                    {
                        Errors.Push(StoredErrorCode.SnapshotInconsistent, layout.TypeIndex, itemIndex: chunkIndex);
                        return;
                    }
                    if (!ValueIdsBySharedIndex.TryAdd(sharedIndex, valueId))
                    {
                        Errors.Push(StoredErrorCode.SnapshotInconsistent, layout.TypeIndex, itemIndex: chunkIndex);
                        return;
                    }
                    if (bytes != 0)
                    {
                        Values.ResizeUninitialized(end);
                        UnsafeUtility.MemCpy((byte*)Values.AsArray().GetUnsafePtr() + start, source, bytes);
                    }
                    layout.ValueByteLength += bytes;
                    layout.SharedValueCount++;
                }

                var entities = chunk.Entities;
                do
                {
                    Entities.Add(entities[rows.Current]);
                    SharedValueIds.Add(valueId);
                    layout.EntityCount++;
                } while (rows.MoveNext());
                Types[Slot] = layout;
            }
        }
    }
}
