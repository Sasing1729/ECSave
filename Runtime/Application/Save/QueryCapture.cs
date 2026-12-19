using System;
using System.Collections.Generic;
using ECSave.Application.Execution;
using ECSave.Application.Pipeline;
using ECSave.Application.Registry;
using ECSave.Codec;
using ECSave.Codec.Store;
using ECSave.Dod.Jobs;
using ECSave.Dod.Store;
using ECSave.EcsGateway.Managed;
using ECSave.EcsGateway.Unmanaged;
using ECSave.Registration;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using static ECSave.Application.Save.SnapshotSize;

namespace ECSave.Application.Save
{
    internal sealed class QueryCapture : IDisposable
    {
        private readonly EntityQuery _query;
        private readonly bool _isBuffer;
        private readonly bool _checkPresence;
        private CaptureScratch _scratch;

        internal QueryCapture(EntityQuery query, int chunks, bool isBuffer, bool checkPresence, BufferScope buffers)
        {
            _query = query;
            _isBuffer = isBuffer;
            _checkPresence = checkPresence;
            int elementChunks = isBuffer ? chunks : 0;
            _scratch = new CaptureScratch
            {
                ChunkCounts = buffers.AllocateArray<int>(chunks),
                ChunkOffsets = buffers.AllocateArray<int>(chunks),
                ChunkElementCounts = buffers.AllocateArray<int>(elementChunks),
                ChunkElementOffsets = buffers.AllocateArray<int>(elementChunks),
                CapturedChunkCounts = buffers.AllocateArray<int>(chunks),
                CapturedChunkElementCounts = buffers.AllocateArray<int>(elementChunks),
            };
        }

        internal JobHandle ScheduleCount(EntityTypeHandle entityType, TypeAccess access, ErrorWriter errors) =>
            ChunkJob<CountChunkJob>.ScheduleParallel(_query, entityType, new CountChunkJob
            {
                Counts = _scratch.ChunkCounts, BufferElementCounts = _scratch.ChunkElementCounts,
                IsBuffer = _isBuffer, CheckTargetPresence = _checkPresence, Access = access, Errors = errors,
            }, default);

        internal bool TryCountWholeChunks() => !_checkPresence && EcsQueries.TryCopyWholeChunkCounts(_query, _scratch.ChunkCounts);

        internal int CountRows() => WriteOffsets(_scratch.ChunkCounts, _scratch.ChunkOffsets);
        internal int CountElements() => WriteOffsets(_scratch.ChunkElementCounts, _scratch.ChunkElementOffsets);
        internal int CountOccupiedChunks()
        {
            int count = 0;
            foreach (int rows in _scratch.ChunkCounts)
                if (rows != 0) count++;
            return count;
        }

        internal JobHandle ScheduleShared(SystemBase system, EntityTypeHandle entityType, in TypeSnapshot layout,
            in SnapshotData snapshot, ErrorWriter errors, JobHandle dependency) =>
            ChunkJob<CaptureSharedSnapshotJob>.ScheduleParallel(_query, entityType, new CaptureSharedSnapshotJob
            {
                RowCounts = _scratch.ChunkCounts, RowOffsets = _scratch.ChunkOffsets, CapturedCounts = _scratch.CapturedChunkCounts,
                Entities = snapshot.Entities.GetSubArray(layout.EntityOffset, layout.EntityCount),
                RowSharedIndices = snapshot.SharedValueIds.GetSubArray(layout.SharedValueIdOffset, layout.EntityCount),
                Access = EcsTypes.GetTypeAccess(system, TypeKind.SharedComponent, layout.TypeIndex), Errors = errors,
            }, dependency);

        internal JobHandle ScheduleChunk(EntityManager manager, IChunkSnapshotCaptureScheduler scheduler,
            in TypeDescriptor type, in TypeSnapshot layout, in SnapshotData snapshot, BufferScope scratch,
            ErrorWriter errors, JobHandle dependency)
        {
            var groupIndices = scratch.AllocateArray<int>(_scratch.ChunkCounts.Length, NativeArrayOptions.UninitializedMemory);
            int group = 0;
            for (int index = 0; index < groupIndices.Length; index++)
                groupIndices[index] = _scratch.ChunkCounts[index] != 0 ? group++ : -1;
            var args = new ChunkSnapshotCaptureArgs(manager, _query, _scratch.ChunkCounts, _scratch.ChunkOffsets, groupIndices,
                snapshot.ChunkEntities.GetSubArray(layout.ChunkEntityOffset, layout.ChunkEntityCount),
                snapshot.ChunkGroupMemberRanges.GetSubArray(layout.ChunkGroupMemberRangeOffset, layout.ChunkGroupCount),
                snapshot.Values.GetSubArray(layout.ValueByteOffset, layout.ValueByteLength), type.RuntimeSize, errors);
            return scheduler.ScheduleCapture(in args, dependency);
        }

        internal void CheckChunkRanges(NativeArray<int2> captured)
        {
            int group = 0;
            for (int chunk = 0; chunk < _scratch.ChunkCounts.Length; chunk++)
            {
                int rows = _scratch.ChunkCounts[chunk];
                if (rows == 0) continue;
                var range = captured[group++];
                if (range.x != _scratch.ChunkOffsets[chunk] || range.y != rows)
                    throw new PipelineFailureException(StoredErrorCode.SnapshotInconsistent);
            }
        }

        internal JobHandle ScheduleValues(SystemBase system, EntityTypeHandle entityType, in TypeDescriptor type,
            in TypeSnapshot layout, in SnapshotData snapshot, BufferScope scratch, ErrorWriter errors, JobHandle dependency)
        {
            bool enableable = (type.Flags & TypeFlags.Enableable) != 0;
            _scratch.EnableStates = scratch.AllocateArray<byte>(enableable ? layout.EntityCount : 0);
            var values = new CaptureSectionJob
            {
                PlannedChunkCounts = _scratch.ChunkCounts, ChunkOffsets = _scratch.ChunkOffsets,
                PlannedChunkElementCounts = _scratch.ChunkElementCounts, ChunkElementOffsets = _scratch.ChunkElementOffsets,
                CapturedChunkCounts = _scratch.CapturedChunkCounts, CapturedChunkElementCounts = _scratch.CapturedChunkElementCounts,
                EntityOutput = snapshot.Entities, ValueOutput = snapshot.Values, BufferRangeOutput = snapshot.BufferRanges,
                EnableStateOutput = _scratch.EnableStates, Access = EcsTypes.GetTypeAccess(system, type.Kind, type.TypeIndex),
                Kind = type.Kind, TypeIndex = type.TypeIndex, RuntimeSize = type.RuntimeSize,
                EntityOffset = layout.EntityOffset, EntityCount = layout.EntityCount,
                ValueByteOffset = layout.ValueByteOffset, ValueByteLength = layout.ValueByteLength,
                BufferRangeOffset = layout.BufferRangeOffset, BufferElementByteOffset = layout.BufferElementByteOffset,
                BufferElementByteLength = layout.BufferElementByteLength, IsEnableable = enableable,
                CheckTargetPresence = _checkPresence, Errors = errors,
            };
            var captured = ChunkJob<CaptureSectionJob>.ScheduleParallel(_query, entityType, values, dependency);
            if (layout.EnableBitsLength == 0) return captured;
            try
            {
                return new PackEnableBitsJob
                {
                    RowStates = _scratch.EnableStates, PackedBits = snapshot.EnableBits,
                    RowCount = layout.EntityCount, PackedByteOffset = layout.EnableBitsOffset, Errors = errors,
                }.Schedule(layout.EnableBitsLength, 64, captured);
            }
            catch
            {
                captured.Complete();
                throw;
            }
        }

        internal JobHandle ScheduleEntities(EntityTypeHandle entityType, int offset, int count, int typeIndex,
            NativeArray<Entity> output, ErrorWriter errors, JobHandle dependency) =>
            ChunkJob<CaptureFilterEntitiesJob>.ScheduleParallel(_query, entityType, new CaptureFilterEntitiesJob
            {
                PlannedChunkCounts = _scratch.ChunkCounts, ChunkOffsets = _scratch.ChunkOffsets,
                CapturedChunkCounts = _scratch.CapturedChunkCounts, EntityOutput = output,
                OutputOffset = offset, OutputCount = count, TypeIndex = typeIndex, Errors = errors,
            }, dependency);

        internal void CheckTotals()
        {
            CheckTotals(_scratch.ChunkCounts, _scratch.CapturedChunkCounts);
            CheckTotals(_scratch.ChunkElementCounts, _scratch.CapturedChunkElementCounts);
        }

        private static int WriteOffsets(NativeArray<int> counts, NativeArray<int> offsets)
        {
            int length = 0;
            for (int i = 0; i < counts.Length; i++)
            {
                offsets[i] = length;
                length = RequireInt((long)length + counts[i]);
            }
            return length;
        }

        private static void CheckTotals(NativeArray<int> planned, NativeArray<int> captured)
        {
            for (int i = 0; i < planned.Length; i++)
                if (planned[i] != captured[i]) throw new PipelineFailureException(StoredErrorCode.SnapshotInconsistent);
        }

        public void Dispose() => EcsQueries.Dispose(_query);
    }
}
