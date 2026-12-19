using System;
using System.Collections.Generic;
using ECSave.Application.Execution;
using ECSave.Application.Pipeline;
using ECSave.Codec;
using ECSave.Codec.Format;
using ECSave.Codec.Store;
using ECSave.Dod.Jobs;
using ECSave.Dod.Store;
using ECSave.Registration;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using Unity.Jobs;
using static ECSave.Application.Save.SaveSectionLayout;

namespace ECSave.Application.Save
{
    internal static class SaveSectionMetadata
    {
        internal static unsafe int WriteValueMetadata(byte* output, in TypeDescriptor type, in TypeSnapshot captured, int elementCount,
            NativeArray<EntityRefDescriptor>.ReadOnly references, in IndexedSaveSnapshot indexed,
            NativeArray<int> sourceRowsByEntity, NativeArray<int> sourceOrder)
        {
            if (type.RefStart < 0 || type.RefStart > references.Length - type.RefCount)
                throw new PipelineFailureException(StoredErrorCode.SnapshotInconsistent);
            bool isBuffer = type.Kind == TypeKind.Buffer;
            var kind = isBuffer ? SectionKind.Buffer : SectionKind.Component;
            var header = MakeHeader(in type, captured.EntityCount, elementCount, captured.EnableBitsLength != 0);
            var layout = RequireLayout(kind, in header);
            TypeSectionFormat.WriteHeader(output, kind, in header);
            int cursor = layout.ReferenceOffsets;
            for (int index = 0; index < type.RefCount; index++, cursor += sizeof(uint))
                CanonicalFormat.WriteU32(output + cursor, (uint)references[type.RefStart + index].CanonicalOffset);

            cursor = layout.EntityIndices;
            int bitsOffset = layout.EnableBits;
            int elementCountsOffset = layout.ElementCounts;
            for (int i = 0; i < captured.EnableBitsLength; i++) output[bitsOffset + i] = 0;
            MapEntityRows(in indexed, in captured, sourceRowsByEntity);
            int destinationRow = 0;
            int writtenElements = 0;
            for (int index = 0; index < sourceRowsByEntity.Length; index++)
            {
                int sourceRow = sourceRowsByEntity[index];
                if (sourceRow < 0) continue;
                if (isBuffer)
                {
                    var range = indexed.Data.BufferRanges[captured.BufferRangeOffset + sourceRow];
                    if (range.x < 0 || range.y < 0 || range.x > elementCount - range.y ||
                        range.y > elementCount - writtenElements)
                        throw new PipelineFailureException(StoredErrorCode.SnapshotInconsistent);
                    sourceOrder[2 * destinationRow] = range.x;
                    sourceOrder[2 * destinationRow + 1] = range.y;
                    CanonicalFormat.WriteU32(output + elementCountsOffset + destinationRow * sizeof(uint), (uint)range.y);
                    writtenElements += range.y;
                }
                else sourceOrder[destinationRow] = sourceRow;
                CanonicalFormat.WriteU32(output + cursor, (uint)index);
                cursor += sizeof(uint);
                if (captured.EnableBitsLength != 0 &&
                    (indexed.Data.EnableBits[captured.EnableBitsOffset + (sourceRow >> 3)] & (1 << (sourceRow & 7))) != 0)
                    output[bitsOffset + (destinationRow >> 3)] |= (byte)(1 << (destinationRow & 7));
                destinationRow++;
            }
            if (isBuffer && writtenElements != elementCount) throw new PipelineFailureException(StoredErrorCode.SnapshotInconsistent);
            return layout.Values;
        }

        internal static unsafe int WriteChunkMetadata(byte* output, in TypeDescriptor type, in TypeSnapshot captured,
            in IndexedSaveSnapshot indexed, NativeArray<int> sourceGroupsByFirstMember, NativeArray<int> sourceOrder)
        {
            int groups = captured.ChunkGroupCount;
            int memberCount = captured.ChunkEntityCount;
            using var members = new NativeArray<int>(memberCount, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            var memberIndices = members;
            var memberRanges = indexed.Data.ChunkGroupMemberRanges.GetSubArray(captured.ChunkGroupMemberRangeOffset, groups);
            using var seen = new NativeParallelHashSet<int>(memberCount, Allocator.Persistent);
            for (int index = 0; index < sourceGroupsByFirstMember.Length; index++) sourceGroupsByFirstMember[index] = -1;

            int nextMember = 0;
            for (int group = 0; group < groups; group++)
            {
                var range = memberRanges[group];
                if (range.x != nextMember || range.y <= 0 || range.y > memberCount - nextMember)
                    throw new PipelineFailureException(StoredErrorCode.SnapshotInconsistent);
                for (int member = 0; member < range.y; member++)
                {
                    var entity = indexed.Data.ChunkEntities[captured.ChunkEntityOffset + nextMember + member];
                    if (!indexed.Table.Positions.TryGetValue(entity, out int index) ||
                        (uint)index >= (uint)indexed.Table.Exists.Length || indexed.Table.Exists[index] == 0 || !seen.Add(index))
                        throw new PipelineFailureException(StoredErrorCode.SnapshotInconsistent);
                    memberIndices[nextMember + member] = index;
                }
                memberIndices.GetSubArray(nextMember, range.y).Sort();
                sourceGroupsByFirstMember[memberIndices[nextMember]] = group;
                nextMember += range.y;
            }
            if (nextMember != memberCount) throw new PipelineFailureException(StoredErrorCode.SnapshotInconsistent);

            var header = MakeHeader(in type, groups, memberCount);
            var layout = RequireLayout(SectionKind.ChunkComponent, in header);
            TypeSectionFormat.WriteHeader(output, SectionKind.ChunkComponent, in header);
            int countsOffset = layout.ElementCounts;
            int memberOffset = layout.EntityIndices;
            int destinationGroup = 0;
            for (int first = 0; first < sourceGroupsByFirstMember.Length; first++)
            {
                int group = sourceGroupsByFirstMember[first];
                if (group < 0) continue;
                sourceOrder[destinationGroup] = group;
                var range = memberRanges[group];
                CanonicalFormat.WriteU32(output + countsOffset + destinationGroup * sizeof(uint), (uint)range.y);
                for (int member = 0; member < range.y; member++, memberOffset += sizeof(uint))
                    CanonicalFormat.WriteU32(output + memberOffset, (uint)memberIndices[range.x + member]);
                destinationGroup++;
            }
            return layout.Values;
        }

        internal static void MapEntityRows(in IndexedSaveSnapshot indexed, in TypeSnapshot captured, NativeArray<int> sourceRowsByEntity)
        {
            for (int index = 0; index < sourceRowsByEntity.Length; index++) sourceRowsByEntity[index] = -1;
            for (int row = 0; row < captured.EntityCount; row++)
            {
                var entity = indexed.Data.Entities[captured.EntityOffset + row];
                if (!indexed.Table.Positions.TryGetValue(entity, out int index) ||
                    (uint)index >= (uint)sourceRowsByEntity.Length || indexed.Table.Exists[index] == 0 ||
                    sourceRowsByEntity[index] != -1)
                    throw new PipelineFailureException(StoredErrorCode.SnapshotInconsistent);
                sourceRowsByEntity[index] = row;
            }
        }
    }
}
