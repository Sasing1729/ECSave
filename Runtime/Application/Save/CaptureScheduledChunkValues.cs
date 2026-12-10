using ECSave.Codec;
using ECSave.Dod.Store;
using ECSave.EcsGateway.Managed;
using ECSave.Registration;
using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;

namespace ECSave.Application.Save
{
    internal static class CaptureScheduledChunkValues
    {
        internal static JobHandle Schedule(IScheduledChunkSnapshotCaptureScheduler scheduler,
            in ScheduledChunkSnapshotCaptureArgs args, JobHandle dependency)
        {
            var output = args.Output;
            var prepared = new PrepareSection
            {
                Types = output.Types, Values = output.Values, Ranges = output.ChunkGroupMemberRanges,
                Members = output.ChunkEntities, TypeIndex = args.TypeIndex, Slot = args.Slot, Stride = args.Stride,
                Alignment = EcsTypes.GetSnapshotValueAlignment(args.TypeIndex), Errors = args.Errors,
            }.Schedule(dependency);
            try { return scheduler.ScheduleCapture(in args, prepared); }
            catch
            {
                prepared.Complete();
                throw;
            }
        }

        [BurstCompile]
        private struct PrepareSection : IJob
        {
            public NativeArray<TypeSnapshot> Types;
            public NativeList<byte> Values;
            [ReadOnly] public NativeList<int2> Ranges;
            [ReadOnly] public NativeList<Entity> Members;
            public int TypeIndex, Slot, Stride, Alignment;
            public ErrorWriter Errors;

            public void Execute()
            {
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
                    Kind = TypeKind.ChunkComponent, TypeIndex = TypeIndex, ValueByteOffset = start,
                    ChunkEntityOffset = Members.Length, ChunkGroupMemberRangeOffset = Ranges.Length,
                };
            }
        }
    }
}
