using ECSave;
using ECSave.Codec.Format;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;

namespace ECSave.Dod.Validation
{
    internal static unsafe class TypeSectionValidator
    {
        internal static bool ValidateRowIndices(byte* data, int offset, uint count, int entityCount,
            NativeArray<byte> entityBits, out StoredErrorCode error) =>
            ValidateRowIndicesRange(data, offset, 0, count, entityCount, entityBits, out error);

        internal static bool ValidateRowIndicesRange(byte* data, int offset, uint start, uint count, int entityCount,
            NativeArray<byte> entityBits, out StoredErrorCode error)
        {
            error = StoredErrorCode.SectionMalformed;
            uint end = start + count;
            uint previous = start == 0 ? 0 : CanonicalFormat.ReadU32(data + offset + (long)(start - 1) * 4);
            for (uint i = start; i < end; i++)
            {
                uint entityIndex = CanonicalFormat.ReadU32(data + offset + (long)i * 4);
                if (entityIndex >= entityCount || (i > 0 && entityIndex <= previous) ||
                    !GetBit(entityBits, (int)entityIndex)) return false;
                previous = entityIndex;
            }
            error = default;
            return true;
        }

        internal static bool ValidateEnableBits(byte* data, int offset, uint count, bool present, out StoredErrorCode error)
        {
            error = default;
            if (!present || count == 0 || (count & 7) == 0) return true;
            int lastByte = offset + (int)((count - 1) >> 3);
            int usedBits = (int)(count & 7);
            byte unusedMask = (byte)~((1 << usedBits) - 1);
            if ((data[lastByte] & unusedMask) != 0)
            {
                error = StoredErrorCode.SectionMalformed;
                return false;
            }
            return true;
        }

        internal static bool ValidateReferenceOffsets(byte* data, int offset, ushort count, uint elementSize,
            out StoredErrorCode error)
        {
            error = StoredErrorCode.RefOffsetsMismatch;
            uint previousEnd = 0;
            for (int i = 0; i < count; i++)
            {
                uint fieldOffset = CanonicalFormat.ReadU32(data + offset + i * 4);
                if (fieldOffset > elementSize || elementSize - fieldOffset < 4 ||
                    (i > 0 && fieldOffset < previousEnd)) return false;
                previousEnd = fieldOffset + 4;
            }
            error = default;
            return true;
        }

        internal static bool ValidateReferences(byte* data, int valuesOffset, uint valueCount, uint elementSize,
            byte* refOffsets, ushort refCount, int entityCount, out StoredErrorCode error) =>
            ValidateReferencesRange(data, valuesOffset, 0, valueCount, elementSize, refOffsets, refCount, entityCount, out error);

        internal static bool ValidateReferencesRange(byte* data, int valuesOffset, uint start, uint count, uint elementSize,
            byte* refOffsets, ushort refCount, int entityCount, out StoredErrorCode error)
        {
            error = StoredErrorCode.RefOutOfRange;
            uint end = start + count;
            for (uint row = start; row < end; row++)
            {
                byte* value = data + valuesOffset + (long)row * elementSize;
                for (int field = 0; field < refCount; field++)
                {
                    uint offset = CanonicalFormat.ReadU32(refOffsets + field * 4);
                    uint referenceId = CanonicalFormat.ReadU32(value + offset);
                    if (!ReferenceIdFormat.IsInRange(referenceId, entityCount)) return false;
                }
            }
            error = default;
            return true;
        }

        internal static bool ValidateBufferElementCounts(byte* data, SectionEntry section, out StoredErrorCode error)
        {
            error = StoredErrorCode.SectionMalformed;
            ulong total = 0;
            for (uint i = 0; i < section.Count; i++)
                total += CanonicalFormat.ReadU32(data + section.ElementCountsOffset + (long)i * 4);
            if (total != section.TotalElementCount) return false;
            error = default;
            return true;
        }

        internal static bool ValidateValueIds(byte* data, int offset, uint count, uint valueCount, out StoredErrorCode error)
        {
            error = StoredErrorCode.SectionMalformed;
            uint nextValueId = 0;
            for (uint i = 0; i < count; i++)
            {
                uint id = CanonicalFormat.ReadU32(data + offset + (long)i * 4);
                if (id >= valueCount || id > nextValueId) return false;
                if (id == nextValueId) nextValueId++;
            }
            if (nextValueId != valueCount) return false;
            error = default;
            return true;
        }

        internal static bool ValidateChunkMembers(byte* data, SectionEntry section, int entityCount,
            NativeArray<byte> entityBits, NativeArray<byte> membershipBits, out StoredErrorCode error)
        {
            error = StoredErrorCode.SectionMalformed;
            for (int i = 0; i < membershipBits.Length; i++) membershipBits[i] = 0;
            ulong totalMembers = 0;
            uint previousGroupFirst = 0;
            for (uint group = 0; group < section.Count; group++)
            {
                uint memberCount = CanonicalFormat.ReadU32(data + section.ElementCountsOffset + (long)group * 4);
                if (memberCount == 0) return false;
                totalMembers += memberCount;
                if (totalMembers > section.TotalElementCount) return false;

                uint first = 0;
                uint previous = 0;
                for (uint member = 0; member < memberCount; member++)
                {
                    uint entityIndex = CanonicalFormat.ReadU32(data + section.EntityIndicesOffset +
                        ((long)totalMembers - memberCount + member) * 4);
                    if (entityIndex >= entityCount || !GetBit(entityBits, (int)entityIndex) ||
                        (member > 0 && entityIndex <= previous) || GetBit(membershipBits, (int)entityIndex)) return false;
                    if (member == 0) first = entityIndex;
                    previous = entityIndex;
                    SetBit(membershipBits, (int)entityIndex);
                }
                if (group > 0 && first <= previousGroupFirst) return false;
                previousGroupFirst = first;
            }
            if (totalMembers != section.TotalElementCount) return false;
            error = default;
            return true;
        }

        internal static bool ValidateFilterBits(byte* data, SectionEntry section, int entityCount,
            NativeArray<byte> entityBits, out StoredErrorCode error)
        {
            if (!ValidateFilterBitsRange(data, section, 0, (uint)entityCount, entityCount, entityBits, out bool anySet, out error))
                return false;
            if (!anySet)
            {
                error = StoredErrorCode.SectionMalformed;
                return false;
            }
            return true;
        }

        internal static bool ValidateFilterBitsRange(byte* data, SectionEntry section, uint start, uint count, int entityCount,
            NativeArray<byte> entityBits, out bool anySet, out StoredErrorCode error)
        {
            error = StoredErrorCode.SectionMalformed;
            anySet = false;
            int byteCount = (entityCount + 7) / 8;
            if (section.Length != 8 + byteCount) return false;
            byte* bits = data + section.PayloadOffset + 8;
            uint end = start + count;
            for (int i = (int)start; i < (int)end; i++)
            {
                bool set = (bits[i >> 3] & (1 << (i & 7))) != 0;
                if (set && !GetBit(entityBits, i)) return false;
                anySet |= set;
            }
            if (end == (uint)entityCount)
            {
                int used = entityCount & 7;
                if (used != 0 && byteCount > 0 && (bits[byteCount - 1] & (byte)~((1 << used) - 1)) != 0)
                    return false;
            }
            error = default;
            return true;
        }

        internal static bool GetBit(NativeArray<byte> bits, int index) =>
            (bits[index >> 3] & (1 << (index & 7))) != 0;

        private static void SetBit(NativeArray<byte> bits, int index)
        {
            bits[index >> 3] |= (byte)(1 << (index & 7));
        }
    }
}
