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
    internal static class LoadDecodeSectionBuilder
    {
        internal static unsafe LoadDecodeSections SelectLegacySingletonRows(LoadDecodeSections decoded,
            IReadOnlyDictionary<ulong, int> selectedRows, BufferScope buffers)
        {
            if (selectedRows == null) return decoded;
            var result = new DecodeSectionView[decoded.SectionsByType.Count];
            for (int i = 0; i < result.Length; i++)
            {
                var source = decoded.SectionsByType[i];
                result[i] = source;
                if (!selectedRows.TryGetValue(source.Section.TypeKey, out int entityIndex)) continue;
                if (!source.TryFindRow(entityIndex, out int row) || !source.TryGetComponentRow(row, out byte* value) ||
                    !source.TryGetEnabled(row, out bool enabled))
                    throw new PipelineFailureException(StoredErrorCode.SectionMalformed);

                var section = source.Section;
                int refBytes = section.RefFieldCount * sizeof(uint);
                int enableBytes = (section.Flags & 1) != 0 ? 1 : 0;
                var bytes = buffers.AllocateArray<byte>(checked(refBytes + sizeof(uint) + enableBytes + (int)section.ElementSize));
                byte* target = (byte*)bytes.GetUnsafePtr();
                if (refBytes != 0)
                    UnsafeUtility.MemCpy(target, (byte*)source.Bytes.GetUnsafeReadOnlyPtr() + section.RefOffsetsOffset, refBytes);
                section.Count = 1;
                section.RefOffsetsOffset = 0;
                section.EntityIndicesOffset = refBytes;
                section.EnableBitsOffset = enableBytes != 0 ? refBytes + sizeof(uint) : -1;
                section.ValuesOffset = refBytes + sizeof(uint) + enableBytes;
                CanonicalFormat.WriteU32(target + section.EntityIndicesOffset, (uint)entityIndex);
                if (enableBytes != 0) target[section.EnableBitsOffset] = enabled ? (byte)1 : (byte)0;
                if (section.ElementSize != 0) UnsafeUtility.MemCpy(target + section.ValuesOffset, value, section.ElementSize);
                result[i] = new DecodeSectionView { Bytes = bytes, Section = section };
            }
            var paths = decoded.Paths;
            return new LoadDecodeSections(in paths, result);
        }
        private const int SchemaHashOffset = sizeof(ulong);
        private const int ComponentOrBufferRefCountOffset = 25;
        private const int ComponentOrBufferElementSizeOffset = 31;
        private const int GroupedElementSizeOffset = 28;

        internal static DecodeSectionView FromSaveData(in SaveDataView data, in SectionEntry saved, BufferScope buffers) =>
            CreateView(data.SectionBytes, in saved, buffers);

        internal static unsafe DecodeSectionView CreateStagingSection(in SaveDataView data, in SectionEntry saved,
            in TypeDescriptor current, NativeArray<EntityRefDescriptor>.ReadOnly references, int savedValueLength,
            int migratedValueLength, BufferScope buffers)
        {
            var kind = (SectionKind)saved.Kind;
            bool hasReferenceOffsets = kind == SectionKind.Component || kind == SectionKind.Buffer;
            const int frameSize = SaveFormatConstants.SectionFrameSize;
            int referenceBytesAdded = hasReferenceOffsets ? (current.RefCount - saved.RefFieldCount) * sizeof(uint) : 0;
            int valueBytesAdded = migratedValueLength - savedValueLength;
            long length = (long)saved.Length + referenceBytesAdded + valueBytesAdded;
            if (length > int.MaxValue - frameSize) throw new PipelineFailureException(StoredErrorCode.LimitExceeded);

            var staged = saved;
            staged.FrameOffset = 0;
            staged.PayloadOffset = frameSize;
            staged.Length = (int)length;
            staged.SchemaHash = current.SchemaHash;
            staged.ElementSize = (uint)current.ElementSize;
            staged.ValuesOffset = ToStagingOffset(in saved, saved.ValuesOffset) + referenceBytesAdded;
            var bytes = buffers.AllocateArray<byte>(frameSize + staged.Length, NativeArrayOptions.UninitializedMemory);
            var frame = (byte*)NativeArrayUnsafeUtility.GetUnsafePtr(bytes);
            var payload = frame + frameSize;
            CanonicalFormat.WriteU16(frame, staged.Kind);
            CanonicalFormat.WriteU32(frame + sizeof(ushort), (uint)staged.Length);

            if (hasReferenceOffsets)
            {
                staged.RefFieldCount = checked((ushort)current.RefCount);
                staged.RefOffsetsOffset = ToStagingOffset(in saved, saved.RefOffsetsOffset);
                staged.EntityIndicesOffset = ToStagingOffset(in saved, saved.EntityIndicesOffset) + referenceBytesAdded;
                if ((saved.Flags & 1) != 0)
                    staged.EnableBitsOffset = ToStagingOffset(in saved, saved.EnableBitsOffset) + referenceBytesAdded;
                if (kind == SectionKind.Buffer)
                    staged.ElementCountsOffset = ToStagingOffset(in saved, saved.ElementCountsOffset) + referenceBytesAdded;

                CopyBytes(in data, saved.PayloadOffset, bytes, frameSize, saved.RefOffsetsOffset - saved.PayloadOffset);
                for (int index = 0; index < current.RefCount; index++)
                    CanonicalFormat.WriteU32(frame + staged.RefOffsetsOffset + index * sizeof(uint),
                        (uint)references[current.RefStart + index].CanonicalOffset);
                CopyBytes(in data, saved.EntityIndicesOffset, bytes, staged.EntityIndicesOffset,
                    saved.ValuesOffset - saved.EntityIndicesOffset);
                CanonicalFormat.WriteU16(payload + ComponentOrBufferRefCountOffset, staged.RefFieldCount);
                CanonicalFormat.WriteU32(payload + ComponentOrBufferElementSizeOffset, staged.ElementSize);
            }
            else
            {
                CopyBytes(in data, saved.PayloadOffset, bytes, frameSize, saved.ValuesOffset - saved.PayloadOffset);
                int metadataShift = kind == SectionKind.ChunkComponent ? valueBytesAdded : 0;
                staged.EntityIndicesOffset = ToStagingOffset(in saved, saved.EntityIndicesOffset) + metadataShift;
                staged.ElementCountsOffset = ToStagingOffset(in saved, saved.ElementCountsOffset) + metadataShift;
                CanonicalFormat.WriteU32(payload + GroupedElementSizeOffset, staged.ElementSize);
            }

            int sourceValueEnd = saved.ValuesOffset + savedValueLength;
            int destinationValueEnd = staged.ValuesOffset + migratedValueLength;
            CopyBytes(in data, sourceValueEnd, bytes, destinationValueEnd, saved.PayloadOffset + saved.Length - sourceValueEnd);
            CanonicalFormat.WriteU64(payload + SchemaHashOffset, staged.SchemaHash.Low);
            CanonicalFormat.WriteU64(payload + SchemaHashOffset + sizeof(ulong), staged.SchemaHash.High);

            return CreateView(bytes, in staged, buffers);
        }

        internal static int CountValues(in SectionEntry section)
        {
            uint count = (SectionKind)section.Kind switch
            {
                SectionKind.Component or SectionKind.ChunkComponent => section.Count,
                SectionKind.Buffer => section.TotalElementCount,
                SectionKind.SharedComponent => section.ValueCount,
                _ => throw new InvalidOperationException("The section does not contain typed values."),
            };
            if (count > int.MaxValue) throw new PipelineFailureException(StoredErrorCode.LimitExceeded);
            return (int)count;
        }

        private static int ToStagingOffset(in SectionEntry saved, int sourceOffset) =>
            SaveFormatConstants.SectionFrameSize + sourceOffset - saved.PayloadOffset;

        private static void CopyBytes(in SaveDataView data, int sourceOffset, NativeArray<byte> destination, int destinationOffset, int length)
        {
            if (length != 0)
                NativeArray<byte>.Copy(data.ReadBytes(sourceOffset, length), 0, destination, destinationOffset, length);
        }

        private static unsafe DecodeSectionView CreateView(NativeArray<byte> bytes, in SectionEntry section, BufferScope buffers)
        {
            var view = new DecodeSectionView { Bytes = bytes, Section = section };
            if (section.Kind != (ushort)SectionKind.Buffer) return view;
            var elementOffsets = buffers.AllocateArray<int>(checked((int)section.Count + 1), NativeArrayOptions.UninitializedMemory);
            var counts = (byte*)NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(bytes) + section.ElementCountsOffset;
            int total = 0;
            elementOffsets[0] = total;
            for (int row = 0; row < (int)section.Count; row++)
            {
                uint count = CanonicalFormat.ReadU32(counts + row * sizeof(uint));
                if (count > int.MaxValue - total) throw new PipelineFailureException(StoredErrorCode.LimitExceeded);
                total += (int)count;
                elementOffsets[row + 1] = total;
            }
            view.BufferElementOffsets = elementOffsets;
            return view;
        }
    }
}
