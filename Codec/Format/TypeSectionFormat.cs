namespace ECSave.Codec.Format
{
    internal struct TypeSectionHeader
    {
        internal ulong TypeKey;
        internal Bytes16 SchemaHash;
        internal byte Flags;
        internal ushort ReferenceCount;
        internal uint Count;
        internal uint ElementSize;
        internal uint GroupedCount;
    }

    internal struct TypeSectionLayout
    {
        internal int ReferenceOffsets;
        internal int EntityIndices;
        internal int EnableBits;
        internal int ElementCounts;
        internal int Values;
        internal int Length;
    }

    internal static unsafe class TypeSectionFormat
    {
        private const int TypeKeySize = 8;
        private const int SchemaHashSize = 16;
        private const int CommonHeaderSize = TypeKeySize + SchemaHashSize;
        private const int FlagsOffset = CommonHeaderSize;
        private const int ReferenceCountOffset = FlagsOffset + 1;
        private const int RowCountOffset = ReferenceCountOffset + sizeof(ushort);
        private const int RowElementSizeOffset = RowCountOffset + sizeof(uint);
        private const int BufferElementCountOffset = RowElementSizeOffset + sizeof(uint);
        private const int GroupCountOffset = CommonHeaderSize;
        private const int GroupElementSizeOffset = GroupCountOffset + sizeof(uint);
        private const int GroupedCountOffset = GroupElementSizeOffset + sizeof(uint);
        internal const byte EnableBitsFlag = 1;

        internal static bool TryReadHeader(byte* bytes, int length, SectionKind kind, out TypeSectionHeader header)
        {
            header = default;
            if (length < HeaderSize(kind)) return false;

            header.TypeKey = CanonicalFormat.ReadU64(bytes);
            header.SchemaHash = new Bytes16(CanonicalFormat.ReadU64(bytes + TypeKeySize), CanonicalFormat.ReadU64(bytes + 2 * TypeKeySize));
            if (kind == SectionKind.Component || kind == SectionKind.Buffer)
            {
                header.Flags = bytes[FlagsOffset];
                header.ReferenceCount = CanonicalFormat.ReadU16(bytes + ReferenceCountOffset);
                header.Count = CanonicalFormat.ReadU32(bytes + RowCountOffset);
                header.ElementSize = CanonicalFormat.ReadU32(bytes + RowElementSizeOffset);
                if (kind == SectionKind.Buffer) header.GroupedCount = CanonicalFormat.ReadU32(bytes + BufferElementCountOffset);
            }
            else
            {
                header.Count = CanonicalFormat.ReadU32(bytes + GroupCountOffset);
                header.ElementSize = CanonicalFormat.ReadU32(bytes + GroupElementSizeOffset);
                header.GroupedCount = CanonicalFormat.ReadU32(bytes + GroupedCountOffset);
            }
            return true;
        }

        internal static void WriteHeader(byte* bytes, SectionKind kind, in TypeSectionHeader header)
        {
            CanonicalFormat.WriteU64(bytes, header.TypeKey);
            CanonicalFormat.WriteU64(bytes + TypeKeySize, header.SchemaHash.Low);
            CanonicalFormat.WriteU64(bytes + 2 * TypeKeySize, header.SchemaHash.High);
            if (kind == SectionKind.Component || kind == SectionKind.Buffer)
            {
                bytes[FlagsOffset] = header.Flags;
                CanonicalFormat.WriteU16(bytes + ReferenceCountOffset, header.ReferenceCount);
                CanonicalFormat.WriteU32(bytes + RowCountOffset, header.Count);
                CanonicalFormat.WriteU32(bytes + RowElementSizeOffset, header.ElementSize);
                if (kind == SectionKind.Buffer) CanonicalFormat.WriteU32(bytes + BufferElementCountOffset, header.GroupedCount);
            }
            else
            {
                CanonicalFormat.WriteU32(bytes + GroupCountOffset, header.Count);
                CanonicalFormat.WriteU32(bytes + GroupElementSizeOffset, header.ElementSize);
                CanonicalFormat.WriteU32(bytes + GroupedCountOffset, header.GroupedCount);
            }
        }

        internal static bool TryGetLayout(SectionKind kind, in TypeSectionHeader header, out TypeSectionLayout layout)
        {
            layout = default;
            int headerSize = HeaderSize(kind);
            if (headerSize == int.MaxValue) return false;
            ulong countBytes = (ulong)header.Count * sizeof(uint);
            uint valueCount = kind == SectionKind.Buffer || kind == SectionKind.SharedComponent ? header.GroupedCount : header.Count;
            ulong valueBytes = (ulong)valueCount * header.ElementSize;
            if (valueBytes > int.MaxValue) return false;

            ulong referenceOffsets = (uint)headerSize;
            ulong entityIndices = 0, enableBits = 0, elementCounts = 0, values, length;
            if (kind == SectionKind.Component || kind == SectionKind.Buffer)
            {
                entityIndices = referenceOffsets + (ulong)header.ReferenceCount * sizeof(uint);
                enableBits = entityIndices + countBytes;
                ulong afterBits = enableBits + ((header.Flags & EnableBitsFlag) != 0 ? ((ulong)header.Count + 7) / 8 : 0);
                elementCounts = afterBits;
                values = kind == SectionKind.Buffer ? afterBits + countBytes : afterBits;
                length = values + valueBytes;
            }
            else if (kind == SectionKind.SharedComponent)
            {
                entityIndices = (uint)headerSize;
                elementCounts = entityIndices + countBytes;
                values = elementCounts + countBytes;
                length = values + valueBytes;
            }
            else
            {
                values = (uint)headerSize;
                elementCounts = values + valueBytes;
                entityIndices = elementCounts + countBytes;
                length = entityIndices + (ulong)header.GroupedCount * sizeof(uint);
            }
            if (length > int.MaxValue) return false;

            layout = new TypeSectionLayout
            {
                ReferenceOffsets = (int)referenceOffsets,
                EntityIndices = (int)entityIndices,
                EnableBits = (header.Flags & EnableBitsFlag) != 0 ? (int)enableBits : -1,
                ElementCounts = kind == SectionKind.Component ? -1 : (int)elementCounts,
                Values = (int)values,
                Length = (int)length,
            };
            return true;
        }

        private static int HeaderSize(SectionKind kind)
        {
            switch (kind)
            {
                case SectionKind.Component: return BufferElementCountOffset;
                case SectionKind.Buffer: return BufferElementCountOffset + sizeof(uint);
                case SectionKind.SharedComponent:
                case SectionKind.ChunkComponent: return GroupedCountOffset + sizeof(uint);
                default: return int.MaxValue;
            }
        }
    }
}
