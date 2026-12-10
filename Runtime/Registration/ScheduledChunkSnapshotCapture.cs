using System;
using ECSave.Codec;
using ECSave.Codec.Store;
using ECSave.Dod.Store;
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
    public interface IScheduledChunkSnapshotCaptureScheduler
    {
        JobHandle ScheduleCapture(in ScheduledChunkSnapshotCaptureArgs args, JobHandle dependency);
    }

    public readonly struct ScheduledChunkSnapshotCaptureArgs
    {
        internal readonly EntityManager Manager;
        internal readonly EntityQuery Query;
        internal readonly ScheduledValueSnapshot Output;
        internal readonly int TypeIndex, Slot, Stride;
        internal readonly ErrorWriter Errors;

        internal ScheduledChunkSnapshotCaptureArgs(EntityManager manager, EntityQuery query, in TypeDescriptor type,
            int slot, ScheduledValueSnapshot output, ErrorWriter errors)
        {
            Manager = manager;
            Query = query;
            Output = output;
            TypeIndex = type.TypeIndex;
            Slot = slot;
            Stride = type.RuntimeSize;
            Errors = errors;
        }
    }

    public struct GeneratedScheduledChunkSnapshotCaptureWork<T> where T : unmanaged, IComponentData
    {
        private EntityTypeHandle _entityType;
        [ReadOnly] private ComponentTypeHandle<T> _chunkType;
        private NativeArray<TypeSnapshot> _types;
        private NativeList<Entity> _members;
        private NativeList<int2> _ranges;
        private NativeList<byte> _values;
        private int _slot, _stride;
        private ErrorWriter _errors;

        public static unsafe GeneratedScheduledChunkSnapshotCaptureWork<T> Prepare(
            in ScheduledChunkSnapshotCaptureArgs args, out EntityQuery query)
        {
            int stride = EcsStructural.IsZeroSizeChunkValue<T>() ? 0 : sizeof(T);
            if (stride != args.Stride || EcsTypes.GetRuntimeTypeIndex(typeof(T)) != args.TypeIndex)
                throw new ArgumentException("The chunk snapshot layout does not match the requested type.", nameof(args));

            query = args.Query;
            return new GeneratedScheduledChunkSnapshotCaptureWork<T>
            {
                _entityType = EcsTypes.GetEntityTypeHandle(args.Manager),
                _chunkType = EcsTypes.GetChunkComponentReadHandle<T>(args.Manager),
                _types = args.Output.Types, _members = args.Output.ChunkEntities,
                _ranges = args.Output.ChunkGroupMemberRanges, _values = args.Output.Values,
                _slot = args.Slot, _stride = stride, _errors = args.Errors,
            };
        }

        public unsafe void Execute(in ArchetypeChunk chunk, int chunkIndex, bool useEnabledMask, in v128 enabledMask)
        {
            var layout = _types[_slot];
            if (layout.Kind != TypeKind.ChunkComponent) return;

            var view = new ChunkView(in chunk, _entityType, useEnabledMask, in enabledMask);
            var rows = view.Rows();
            if (!rows.MoveNext()) return;

            int valueEnd = _values.Length;
            if (_members.Length > int.MaxValue - view.Count || _ranges.Length == int.MaxValue ||
                !SnapshotValueRange.TryReserve(ref valueEnd, 1, _stride, 1, out int start, out int bytes))
            {
                _errors.Push(StoredErrorCode.LimitExceeded, layout.TypeIndex, itemIndex: chunkIndex);
                return;
            }

            if (bytes != 0)
            {
                T value = view.GetChunkComponentData(ref _chunkType);
                _values.ResizeUninitialized(valueEnd);
                UnsafeUtility.MemCpy((byte*)_values.AsArray().GetUnsafePtr() + start, &value, bytes);
            }

            int firstMember = layout.ChunkEntityCount;
            var entities = view.Entities;
            do { _members.Add(entities[rows.Current]); } while (rows.MoveNext());
            layout.ChunkEntityCount = _members.Length - layout.ChunkEntityOffset;
            _ranges.Add(new int2(firstMember, layout.ChunkEntityCount - firstMember));
            layout.ChunkGroupCount++;
            layout.ValueCount = layout.ChunkGroupCount;
            layout.ValueByteLength += bytes;
            _types[_slot] = layout;
        }
    }
}
