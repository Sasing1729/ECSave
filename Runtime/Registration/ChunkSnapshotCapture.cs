using System;
using ECSave.Codec;
using ECSave.EcsGateway.Managed;
using ECSave.EcsGateway.Unmanaged;
using Unity.Burst.Intrinsics;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;

namespace ECSave.Registration
{
    public interface IChunkSnapshotCaptureScheduler
    {
        JobHandle ScheduleCapture(in ChunkSnapshotCaptureArgs args, JobHandle dependency);
    }

    public readonly struct ChunkSnapshotCaptureArgs
    {
        internal readonly EntityManager Manager;
        internal readonly EntityQuery Query;
        internal readonly NativeArray<int> RowCounts;
        internal readonly NativeArray<int> RowOffsets;
        internal readonly NativeArray<int> GroupIndices;
        internal readonly NativeArray<Entity> Members;
        internal readonly NativeArray<int2> GroupMemberRanges;
        internal readonly NativeArray<byte> Values;
        internal readonly int ValueStride;
        internal readonly ErrorWriter Errors;

        internal ChunkSnapshotCaptureArgs(EntityManager manager, EntityQuery query, NativeArray<int> rowCounts,
            NativeArray<int> rowOffsets, NativeArray<int> groupIndices, NativeArray<Entity> members,
            NativeArray<int2> groupMemberRanges, NativeArray<byte> values, int valueStride, ErrorWriter errors)
        {
            Manager = manager;
            Query = query;
            RowCounts = rowCounts;
            RowOffsets = rowOffsets;
            GroupIndices = groupIndices;
            Members = members;
            GroupMemberRanges = groupMemberRanges;
            Values = values;
            ValueStride = valueStride;
            Errors = errors;
        }
    }

    public struct GeneratedChunkSnapshotCaptureWork<T> where T : unmanaged, IComponentData
    {
        private EntityTypeHandle _entityType;
        [ReadOnly] private ComponentTypeHandle<T> _chunkType;
        [ReadOnly] private NativeArray<int> _rowCounts, _rowOffsets, _groupIndices;
        [NativeDisableParallelForRestriction] private NativeArray<Entity> _members;
        [NativeDisableParallelForRestriction] private NativeArray<int2> _groupMemberRanges;
        [NativeDisableParallelForRestriction] private NativeArray<byte> _values;
        private int _valueStride;
        private ErrorWriter _errors;

        public static unsafe GeneratedChunkSnapshotCaptureWork<T> Prepare(in ChunkSnapshotCaptureArgs args, out EntityQuery query)
        {
            int size = EcsStructural.IsZeroSizeChunkValue<T>() ? 0 : sizeof(T);
            if (args.ValueStride != size || args.RowCounts.Length != args.RowOffsets.Length ||
                args.RowCounts.Length != args.GroupIndices.Length || (long)args.GroupMemberRanges.Length * size != args.Values.Length)
                throw new ArgumentException("The chunk snapshot ranges do not match the requested type.", nameof(args));

            query = args.Query;
            return new GeneratedChunkSnapshotCaptureWork<T>
            {
                _entityType = EcsTypes.GetEntityTypeHandle(args.Manager),
                _chunkType = EcsTypes.GetChunkComponentReadHandle<T>(args.Manager),
                _rowCounts = args.RowCounts, _rowOffsets = args.RowOffsets, _groupIndices = args.GroupIndices,
                _members = args.Members, _groupMemberRanges = args.GroupMemberRanges,
                _values = args.Values, _valueStride = size, _errors = args.Errors,
            };
        }

        public unsafe void Execute(in ArchetypeChunk chunk, int chunkIndex, bool useEnabledMask, in v128 enabledMask)
        {
            if ((uint)chunkIndex >= (uint)_rowCounts.Length)
            {
                _errors.Push(StoredErrorCode.SnapshotInconsistent, itemIndex: chunkIndex);
                return;
            }
            var view = new ChunkView(in chunk, _entityType, useEnabledMask, in enabledMask);
            int count = _rowCounts[chunkIndex];
            int start = _rowOffsets[chunkIndex];
            int group = _groupIndices[chunkIndex];
            if (count < 0 || start < 0 || start > _members.Length - count ||
                (count != 0 && (uint)group >= (uint)_groupMemberRanges.Length))
            {
                _errors.Push(StoredErrorCode.SnapshotInconsistent, itemIndex: chunkIndex);
                return;
            }
            var rows = view.Rows();
            var entities = view.Entities;
            int written = 0;
            while (rows.MoveNext())
            {
                if (written == count)
                {
                    _errors.Push(StoredErrorCode.SnapshotInconsistent, itemIndex: chunkIndex);
                    return;
                }
                _members[start + written++] = entities[rows.Current];
            }
            if (written != count)
            {
                _errors.Push(StoredErrorCode.SnapshotInconsistent, itemIndex: chunkIndex);
                return;
            }
            if (count == 0) return;

            _groupMemberRanges[group] = new int2(start, count);
            if (_valueStride != 0)
            {
                T value = view.GetChunkComponentData(ref _chunkType);
                UnsafeUtility.MemCpy((byte*)_values.GetUnsafePtr() + group * _valueStride, &value, _valueStride);
            }
        }
    }
}
