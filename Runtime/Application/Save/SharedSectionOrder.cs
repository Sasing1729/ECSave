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
using static ECSave.Application.Save.SaveSectionMetadata;

namespace ECSave.Application.Save
{
    internal struct SharedSectionOrder
    {
        private NativeArray<int> _entityIndices;
        private NativeArray<int> _valueIds;
        private NativeArray<int> _sourceValues;
        internal int ValueCount;

        internal static unsafe SharedSectionOrder Build(in IndexedSaveSnapshot indexed, in TypeSnapshot captured, int stride,
            NativeArray<int> sourceRowsByEntity, NativeArray<byte> canonicalValues, BufferScope buffers)
        {
            MapEntityRows(in indexed, in captured, sourceRowsByEntity);
            var result = new SharedSectionOrder
            {
                _entityIndices = buffers.AllocateArray<int>(captured.EntityCount, NativeArrayOptions.UninitializedMemory),
                _valueIds = buffers.AllocateArray<int>(captured.EntityCount, NativeArrayOptions.UninitializedMemory),
                _sourceValues = buffers.AllocateArray<int>(captured.SharedValueCount, NativeArrayOptions.UninitializedMemory),
            };
            using var byHash = new NativeParallelMultiHashMap<ulong, int>(captured.SharedValueCount, Allocator.Persistent);
            using var knownStorage = new NativeArray<int>(captured.SharedValueCount, Allocator.Persistent);
            var knownIds = knownStorage;
            byte* values = (byte*)canonicalValues.GetUnsafeReadOnlyPtr();
            int row = 0;
            for (int index = 0; index < sourceRowsByEntity.Length; index++)
            {
                int sourceRow = sourceRowsByEntity[index];
                if (sourceRow < 0) continue;
                int sourceValue = indexed.Data.SharedValueIds[captured.SharedValueIdOffset + sourceRow];
                if ((uint)sourceValue >= (uint)captured.SharedValueCount)
                    throw new PipelineFailureException(StoredErrorCode.SnapshotInconsistent);
                int known = knownIds[sourceValue];
                if (known == 0)
                {
                    known = result.GetOrAddValue(values, stride, sourceValue, byHash) + 1;
                    knownIds[sourceValue] = known;
                }
                result._entityIndices[row] = index;
                result._valueIds[row++] = known - 1;
            }
            return result;
        }

        private unsafe int GetOrAddValue(byte* values, int stride, int sourceValue, NativeParallelMultiHashMap<ulong, int> byHash)
        {
            if (stride == 0)
            {
                ValueCount = 1;
                return 0;
            }
            byte* candidate = values + stride * sourceValue;
            ulong hash = new Xxh3Hasher().Hash(candidate, stride);
            foreach (int existing in byHash.GetValuesForKey(hash))
                if (UnsafeUtility.MemCmp(candidate, values + stride * _sourceValues[existing], stride) == 0) return existing;
            int id = ValueCount++;
            _sourceValues[id] = sourceValue;
            byHash.Add(hash, id);
            return id;
        }

        internal unsafe void Write(byte* output, in TypeDescriptor type, NativeArray<byte> canonicalValues)
        {
            int count = _entityIndices.Length;
            var header = MakeHeader(in type, count, ValueCount);
            var layout = RequireLayout(SectionKind.SharedComponent, in header);
            TypeSectionFormat.WriteHeader(output, SectionKind.SharedComponent, in header);
            byte* entities = output + layout.EntityIndices;
            byte* ids = output + layout.ElementCounts;
            byte* values = output + layout.Values;
            for (int row = 0; row < count; row++)
            {
                CanonicalFormat.WriteU32(entities + row * sizeof(uint), (uint)_entityIndices[row]);
                CanonicalFormat.WriteU32(ids + row * sizeof(uint), (uint)_valueIds[row]);
            }
            if (type.ElementSize == 0) return;
            byte* source = (byte*)canonicalValues.GetUnsafeReadOnlyPtr();
            for (int value = 0; value < ValueCount; value++)
                UnsafeUtility.MemCpy(values + value * type.ElementSize, source + _sourceValues[value] * type.ElementSize, type.ElementSize);
        }
    }
}
