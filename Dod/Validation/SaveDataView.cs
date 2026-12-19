using ECSave.Codec.Format;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;

namespace ECSave.Dod.Validation
{
    /// <summary>Non-owning view that can only be produced after byte-level validation.</summary>
    internal readonly struct SaveDataView
    {
        public readonly NativeArray<byte>.ReadOnly Bytes;
        public readonly HeaderInfo Header;
        public readonly NativeArray<SectionEntry>.ReadOnly Sections;
        private readonly NativeArray<byte> _source;

        internal readonly NativeArray<SavedEntityRecord>.ReadOnly ValidatedRows;

        internal SaveDataView(NativeArray<byte> bytes, in HeaderInfo header, NativeArray<SectionEntry> sections,
            NativeArray<SavedEntityRecord> rows = default)
        {
            Bytes = bytes.AsReadOnly();
            Header = header;
            Sections = sections.AsReadOnly();
            _source = bytes;
            ValidatedRows = rows.IsCreated ? rows.AsReadOnly() : default;
        }

        internal int EntityCount => Sections.Length == 0 ? 0 : checked((int)Sections[0].Count);

        internal NativeArray<byte> ReadValueBytes(in SectionEntry section, int length) =>
            _source.GetSubArray(section.ValuesOffset, length);

        internal NativeArray<byte> ReadBytes(int offset, int length) => _source.GetSubArray(offset, length);

        internal NativeArray<byte> SectionBytes => _source;

        internal unsafe uint GetReferenceOffset(in SectionEntry section, int index)
        {
            var bytes = (byte*)NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(_source);
            return CanonicalFormat.ReadU32(bytes + section.RefOffsetsOffset + index * sizeof(uint));
        }

        internal unsafe bool TryReadEntities(NativeArray<SavedEntityRecord> destination)
        {
            if (!_source.IsCreated || Sections.Length == 0 || !destination.IsCreated || destination.Length != EntityCount) return false;
            var table = Sections[0];
            if (table.Kind != (ushort)SectionKind.EntityTable || table.PayloadOffset < 0 || table.Length < EntityTableFormat.HeaderSize ||
                table.PayloadOffset > _source.Length - table.Length) return false;
            var bytes = (byte*)NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(_source);
            int cursor = table.PayloadOffset + EntityTableFormat.HeaderSize;
            int end = table.PayloadOffset + table.Length;
            var rows = (SavedEntityRecord*)destination.GetUnsafePtr();
            for (int i = 0; i < destination.Length; i++)
            {
                if (!SavedEntityRecord.TryRead(bytes, ref cursor, end, out rows[i])) return false;
            }
            return cursor == end;
        }
    }
}
