using ECSave.Codec.Format;

namespace ECSave.Dod.Validation
{
    internal struct SavedEntityRecord
    {
        public StoredPersistentId Id;
        public uint LogicalId;
        public byte Exists;
        public byte StateMarker;

        internal static unsafe bool TryRead(byte* bytes, ref int cursor, int end, out SavedEntityRecord record)
        {
            record = default;
            return EntityTableFormat.TryReadRow(bytes, ref cursor, end, out record.Id, out record.LogicalId,
                out record.Exists, out record.StateMarker);
        }
    }
}
