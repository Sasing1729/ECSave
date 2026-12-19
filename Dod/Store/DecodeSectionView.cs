using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using ECSave;
using ECSave.Codec.Format;
using ECSave.Dod.Validation;

namespace ECSave.Dod.Store
{
    /// <summary>
    /// Common view over either a validated SaveData section or its Migration staging section.
    /// The section bytes use the same payload layout in both cases; the owner keeps them alive
    /// until the scheduled apply job completes.
    /// </summary>
    internal unsafe struct DecodeSectionView
    {
        public NativeArray<byte> Bytes;
        public SectionEntry Section;
        // Prefix sums in element units. Buffer sections use Count + 1 entries; others leave it empty.
        public NativeArray<int> BufferElementOffsets;

        public bool TryFindRow(int entityIndex, out int row)
        {
            row = -1;
            if (!IsByteRangeValid(Section.EntityIndicesOffset, Section.Count, sizeof(uint))) return false;
            byte* bytes = (byte*)NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(Bytes);
            int low = 0;
            int high = (int)Section.Count - 1;
            if (entityIndex >= 0 && entityIndex <= high &&
                CanonicalFormat.ReadU32(bytes + Section.EntityIndicesOffset + (long)entityIndex * sizeof(uint)) == (uint)entityIndex)
            {
                row = entityIndex;
                return true;
            }
            while (low <= high)
            {
                int middle = low + ((high - low) >> 1);
                uint candidate = CanonicalFormat.ReadU32(bytes + Section.EntityIndicesOffset + (long)middle * sizeof(uint));
                if (candidate == (uint)entityIndex)
                {
                    row = middle;
                    return true;
                }
                if (candidate < (uint)entityIndex) low = middle + 1;
                else high = middle - 1;
            }
            return false;
        }

        internal bool CoversEveryEntityInOrder(int entityCount)
        {
            if (Section.Kind != (ushort)SectionKind.Component && Section.Kind != (ushort)SectionKind.Buffer &&
                Section.Kind != (ushort)SectionKind.SharedComponent) return false;
            if (Section.Count != entityCount ||
                !IsByteRangeValid(Section.EntityIndicesOffset, Section.Count, sizeof(uint))) return false;
            byte* indices = (byte*)Bytes.GetUnsafeReadOnlyPtr() + Section.EntityIndicesOffset;
            for (int i = 0; i < entityCount; i++)
                if (CanonicalFormat.ReadU32(indices + (long)i * sizeof(uint)) != (uint)i) return false;
            return true;
        }

        /// <summary>Counts or emits one required registry type per selected entity in this section.</summary>
        internal bool AccumulateRequiredType(int typeIndex, NativeArray<int> entryByEntityIndex,
            NativeArray<int> cursors, NativeArray<int> destination)
        {
            uint count;
            switch ((SectionKind)Section.Kind)
            {
                case SectionKind.Component:
                case SectionKind.Buffer:
                case SectionKind.SharedComponent:
                    count = Section.Count;
                    break;
                case SectionKind.ChunkComponent:
                    count = Section.TotalElementCount;
                    break;
                default:
                    return false;
            }

            if (!IsByteRangeValid(Section.EntityIndicesOffset, count, sizeof(uint))) return false;
            byte* indices = (byte*)NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(Bytes) + Section.EntityIndicesOffset;
            for (int row = 0; row < (int)count; row++)
            {
                uint entityIndex = CanonicalFormat.ReadU32(indices + (long)row * sizeof(uint));
                if (entityIndex >= (uint)entryByEntityIndex.Length) return false;
                int entry = entryByEntityIndex[(int)entityIndex] - 1;
                if (entry < 0) continue;
                int cursor = cursors[entry];
                if (destination.IsCreated) destination[cursor] = typeIndex;
                cursors[entry] = checked(cursor + 1);
            }
            return true;
        }

        public bool TryGetComponentRow(int row, out byte* source)
        {
            source = null;
            if (Section.Kind != (ushort)SectionKind.Component ||
                (uint)row >= Section.Count ||
                !IsByteRangeValid(Section.ValuesOffset, Section.Count, Section.ElementSize)) return false;
            source = (byte*)NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(Bytes) +
                     Section.ValuesOffset + (long)row * Section.ElementSize;
            return true;
        }

        public bool TryGetEnabled(int row, out bool enabled)
        {
            enabled = true;
            if ((uint)row >= Section.Count) return false;
            if ((Section.Flags & 1) == 0) return true;
            int bitByte = Section.EnableBitsOffset + (row >> 3);
            if (!IsByteRangeValid(bitByte, 1, 1)) return false;
            byte* bytes = (byte*)NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(Bytes);
            enabled = (bytes[bitByte] & (1 << (row & 7))) != 0;
            return true;
        }

        public bool TryGetBufferRange(int row, out int elementStart, out int elementCount)
        {
            elementStart = 0;
            elementCount = 0;
            if (Section.Kind != (ushort)SectionKind.Buffer || (uint)row >= Section.Count ||
                Section.Count >= int.MaxValue || !BufferElementOffsets.IsCreated ||
                BufferElementOffsets.Length != (int)Section.Count + 1 ||
                !IsByteRangeValid(Section.ElementCountsOffset, Section.Count, sizeof(uint))) return false;

            byte* bytes = (byte*)NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(Bytes);
            int start = BufferElementOffsets[row];
            int end = BufferElementOffsets[row + 1];
            uint encodedCount = CanonicalFormat.ReadU32(bytes + Section.ElementCountsOffset + (long)row * sizeof(uint));
            if (start < 0 || end < start || end > Section.TotalElementCount ||
                (uint)(end - start) != encodedCount) return false;

            elementStart = start;
            elementCount = end - start;
            return true;
        }

        public bool TryGetBufferElement(int elementIndex, out byte* source)
        {
            source = null;
            if (Section.Kind != (ushort)SectionKind.Buffer ||
                (uint)elementIndex >= Section.TotalElementCount ||
                !IsByteRangeValid(Section.ValuesOffset, Section.TotalElementCount, Section.ElementSize)) return false;
            source = (byte*)NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(Bytes) +
                     Section.ValuesOffset + (long)elementIndex * Section.ElementSize;
            return true;
        }

        /// <summary>Validates the contiguous value table for SharedComponent or Chunk Component.</summary>
        public bool TryGetGroupedValueCount(out int count)
        {
            count = 0;
            uint valueCount;
            switch ((SectionKind)Section.Kind)
            {
                case SectionKind.SharedComponent:
                    valueCount = Section.ValueCount;
                    break;
                case SectionKind.ChunkComponent:
                    valueCount = Section.Count;
                    break;
                default:
                    return false;
            }

            if (valueCount > int.MaxValue ||
                !IsByteRangeValid(Section.ValuesOffset, valueCount, Section.ElementSize)) return false;

            count = (int)valueCount;
            return true;
        }

        internal int ReadGroupedEntityIndex(int row) => ReadGroupedIndex(Section.EntityIndicesOffset, row);

        internal int ReadSharedValueId(int row) => ReadGroupedIndex(Section.ElementCountsOffset, row);

        internal int ReadChunkMemberCount(int group) => ReadGroupedIndex(Section.ElementCountsOffset, group);

        private int ReadGroupedIndex(int offset, int row)
        {
            byte* bytes = (byte*)NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(Bytes);
            return checked((int)CanonicalFormat.ReadU32(bytes + offset + (long)row * sizeof(uint)));
        }

        private bool IsByteRangeValid(int offset, uint count, uint stride)
        {
            if (!Bytes.IsCreated || offset < 0) return false;
            long length = (long)count * stride;
            return length >= 0 && (long)offset + length <= Bytes.Length;
        }
    }
}
