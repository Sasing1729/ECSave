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
    internal static class SnapshotAllocator
    {
        internal static SnapshotData AllocateSnapshot(in CompiledRegistryView registry, QueryCapture[] captures,
            QueryCapture[] filterCaptures, BufferScope buffers, BufferScope filterMatchScratch)
        {
            var layouts = buffers.AllocateArray<TypeSnapshot>(registry.TypeCount);
            int entityCount = 0, valueBytes = 0, rangeCount = 0, enableBytes = 0, filterCount = 0;
            int sharedRowCount = 0, sharedIndexCount = 0, chunkGroupCount = 0, chunkMemberCount = 0;
            for (int index = 0; index < layouts.Length; index++)
            {
                var type = registry.Types[index];
                var capture = captures[index];
                int rows = capture?.CountRows() ?? 0;
                int elementCount = type.Kind == TypeKind.Buffer ? capture?.CountElements() ?? 0 : rows;
                bool grouped = type.Kind == TypeKind.SharedComponent || type.Kind == TypeKind.ChunkComponent;
                if (grouped) elementCount = capture?.CountOccupiedChunks() ?? 0;
                int alignment = elementCount != 0 && type.RuntimeSize != 0
                    ? EcsTypes.GetSnapshotValueAlignment(type.TypeIndex) : 1;
                if (!SnapshotValueRange.TryReserve(ref valueBytes, elementCount, type.RuntimeSize, alignment,
                    out int valueOffset, out int bytes))
                    throw new PipelineFailureException(StoredErrorCode.LimitExceeded);
                int bits = (type.Flags & TypeFlags.Enableable) != 0 ? RequireInt((rows + 7L) / 8) : 0;
                int matched = filterCaptures[index]?.CountRows() ?? 0;
                var layout = new TypeSnapshot
                {
                    TypeIndex = type.TypeIndex, Kind = type.Kind,
                    EntityOffset = entityCount, EntityCount = rows,
                    EnableBitsOffset = enableBytes, EnableBitsLength = bits,
                    FilterMatchEntityOffset = filterCount, FilterMatchEntityCount = matched,
                };
                if (type.Kind == TypeKind.Buffer)
                {
                    layout.BufferRangeOffset = rangeCount;
                    layout.BufferElementByteOffset = valueOffset;
                    layout.BufferElementByteLength = bytes;
                    rangeCount = RequireInt((long)rangeCount + rows);
                }
                else
                {
                    layout.ValueByteOffset = valueOffset;
                    layout.ValueByteLength = bytes;
                    layout.ValueCount = elementCount;
                }
                if (type.Kind == TypeKind.SharedComponent)
                {
                    layout.SharedValueIdOffset = sharedRowCount;
                    layout.SharedIndexOffset = sharedIndexCount;
                    layout.SharedValueCount = elementCount;
                    sharedRowCount = RequireInt((long)sharedRowCount + rows);
                    sharedIndexCount = RequireInt((long)sharedIndexCount + elementCount);
                }
                if (type.Kind == TypeKind.ChunkComponent)
                {
                    layout.EntityCount = 0;
                    layout.ChunkGroupMemberRangeOffset = chunkGroupCount;
                    layout.ChunkGroupCount = elementCount;
                    layout.ChunkEntityOffset = chunkMemberCount;
                    layout.ChunkEntityCount = rows;
                    chunkGroupCount = RequireInt((long)chunkGroupCount + elementCount);
                    chunkMemberCount = RequireInt((long)chunkMemberCount + rows);
                }
                layouts[index] = layout;
                entityCount = RequireInt((long)entityCount + layout.EntityCount);
                enableBytes = RequireInt((long)enableBytes + bits);
                filterCount = RequireInt((long)filterCount + matched);
            }
            return new SnapshotData
            {
                Types = layouts, TypeCount = layouts.Length,
                Entities = buffers.AllocateArray<Entity>(entityCount, NativeArrayOptions.UninitializedMemory),
                Values = buffers.AllocateArray<byte>(valueBytes, NativeArrayOptions.UninitializedMemory),
                EnableBits = buffers.AllocateArray<byte>(enableBytes, NativeArrayOptions.UninitializedMemory),
                BufferRanges = buffers.AllocateArray<int2>(rangeCount, NativeArrayOptions.UninitializedMemory),
                SharedValueIds = buffers.AllocateArray<int>(sharedRowCount, NativeArrayOptions.UninitializedMemory),
                SharedIndices = buffers.AllocateArray<int>(sharedIndexCount, NativeArrayOptions.UninitializedMemory),
                ChunkGroupMemberRanges = buffers.AllocateArray<int2>(chunkGroupCount),
                ChunkEntities = buffers.AllocateArray<Entity>(chunkMemberCount, NativeArrayOptions.UninitializedMemory),
                FilterMatchEntities = filterMatchScratch.AllocateArray<Entity>(filterCount, NativeArrayOptions.UninitializedMemory),
            };
        }
    }
}
