using System;
using System.Collections.Generic;
using ECSave.Application.Execution;
using ECSave.Application.Pipeline;
using ECSave.Codec.Format;
using ECSave.Codec.Store;
using ECSave.Dod.Store;
using ECSave.Dod.Validation;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;

namespace ECSave.Application.Load
{
    internal readonly struct DeltaFallbackRow
    {
        internal readonly int EntityIndex, ElementCount;
        internal readonly bool Enabled;
        internal readonly NativeArray<byte>.ReadOnly CanonicalBytes;

        internal DeltaFallbackRow(int entityIndex, int elementCount, bool enabled, NativeArray<byte>.ReadOnly canonicalBytes)
        {
            EntityIndex = entityIndex;
            ElementCount = elementCount;
            Enabled = enabled;
            CanonicalBytes = canonicalBytes;
        }
    }

    internal static unsafe class DeltaValueSections
    {
        internal static DecodeSectionView Merge(in DecodeSectionView saved, in TypeDescriptor type,
            NativeArray<EntityRefDescriptor>.ReadOnly fields, IReadOnlyList<DeltaFallbackRow> fallback, BufferScope buffers)
        {
            if (fallback.Count == 0) return saved;
            var kind = type.Kind switch
            {
                TypeKind.Component => SectionKind.Component,
                TypeKind.Buffer => SectionKind.Buffer,
                TypeKind.SharedComponent => SectionKind.SharedComponent,
                _ => throw new ArgumentException("Only Component, Buffer and SharedComponent can have Delta fallback values."),
            };
            int savedCount = checked((int)saved.Section.Count);
            var rows = new SortedDictionary<int, DeltaFallbackRow>();
            for (int row = 0; row < savedCount; row++)
            {
                if (!saved.TryGetEnabled(row, out bool enabled))
                    throw new PipelineFailureException(StoredErrorCode.SectionMalformed);
                int entity = saved.ReadGroupedEntityIndex(row);
                int elements = 1;
                int value = row;
                if (kind == SectionKind.Buffer && !saved.TryGetBufferRange(row, out value, out elements))
                    throw new PipelineFailureException(StoredErrorCode.SectionMalformed);
                if (kind == SectionKind.SharedComponent) value = saved.ReadSharedValueId(row);
                int start = checked(saved.Section.ValuesOffset + value * type.ElementSize);
                var bytes = saved.Bytes.GetSubArray(start, checked(elements * type.ElementSize));
                rows.Add(entity, new DeltaFallbackRow(entity, elements, enabled, bytes.AsReadOnly()));
            }
            foreach (var candidate in fallback)
            {
                if (candidate.EntityIndex < 0 || candidate.ElementCount < 0 ||
                    (kind != SectionKind.Buffer && candidate.ElementCount != 1) ||
                    candidate.CanonicalBytes.Length != (long)candidate.ElementCount * type.ElementSize)
                    throw new PipelineFailureException(StoredErrorCode.SectionMalformed);
                rows.TryAdd(candidate.EntityIndex, candidate);
            }

            long elementsTotal = 0;
            foreach (var row in rows.Values) elementsTotal += row.ElementCount;
            if (elementsTotal > int.MaxValue) throw new PipelineFailureException(StoredErrorCode.LimitExceeded);
            byte flags = (type.Flags & TypeFlags.Enableable) == 0 ? (byte)0 : TypeSectionFormat.EnableBitsFlag;
            var header = new TypeSectionHeader
            {
                TypeKey = type.TypeKey, SchemaHash = type.SchemaHash, Count = (uint)rows.Count,
                ElementSize = (uint)type.ElementSize, GroupedCount = (uint)elementsTotal, Flags = flags,
                ReferenceCount = checked((ushort)type.RefCount),
            };
            if (!TypeSectionFormat.TryGetLayout(kind, in header, out var layout) ||
                layout.Length > SaveFormatConstants.MaxUncompressedSize)
                throw new PipelineFailureException(StoredErrorCode.LimitExceeded);

            var payload = buffers.AllocateArray<byte>(layout.Length);
            var offsets = kind == SectionKind.Buffer ? buffers.AllocateArray<int>(checked(rows.Count + 1)) : default;
            var output = (byte*)payload.GetUnsafePtr();
            TypeSectionFormat.WriteHeader(output, kind, in header);
            if (kind != SectionKind.SharedComponent)
                for (int index = 0; index < type.RefCount; index++)
                    CanonicalFormat.WriteU32(output + layout.ReferenceOffsets + index * sizeof(uint),
                        (uint)fields[type.RefStart + index].CanonicalOffset);
            int cursor = 0, rowIndex = 0, elementOffset = 0;
            foreach (var value in rows.Values)
            {
                CanonicalFormat.WriteU32(output + layout.EntityIndices + rowIndex * sizeof(uint), (uint)value.EntityIndex);
                if (layout.EnableBits >= 0 && value.Enabled)
                    output[layout.EnableBits + (rowIndex >> 3)] |= (byte)(1 << (rowIndex & 7));
                if (kind == SectionKind.Buffer)
                {
                    CanonicalFormat.WriteU32(output + layout.ElementCounts + rowIndex * sizeof(uint), (uint)value.ElementCount);
                    elementOffset += value.ElementCount;
                    offsets[rowIndex + 1] = elementOffset;
                }
                if (kind == SectionKind.SharedComponent)
                    CanonicalFormat.WriteU32(output + layout.ElementCounts + rowIndex * sizeof(uint), (uint)rowIndex);
                int length = value.CanonicalBytes.Length;
                if (length > 0)
                    UnsafeUtility.MemCpy(output + layout.Values + cursor, value.CanonicalBytes.GetUnsafeReadOnlyPtr(), length);
                cursor += length;
                rowIndex++;
            }

            return new DecodeSectionView
            {
                Bytes = payload,
                BufferElementOffsets = offsets,
                Section = new SectionEntry
                {
                    Kind = (ushort)kind, Length = layout.Length, TypeKey = type.TypeKey, SchemaHash = type.SchemaHash,
                    Count = header.Count, ElementSize = header.ElementSize, Flags = header.Flags, RefFieldCount = header.ReferenceCount,
                    EntityIndicesOffset = layout.EntityIndices, EnableBitsOffset = layout.EnableBits,
                    ElementCountsOffset = layout.ElementCounts, ValuesOffset = layout.Values,
                    RefOffsetsOffset = layout.ReferenceOffsets, TotalElementCount = header.GroupedCount,
                    ValueCount = kind == SectionKind.SharedComponent ? header.GroupedCount : 0,
                },
            };
        }
    }
}
