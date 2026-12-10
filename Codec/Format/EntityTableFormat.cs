namespace ECSave.Codec.Format
{
    internal static unsafe class EntityTableFormat
    {
        internal const int HeaderSize = 2 * sizeof(uint);
        private const int IdentityTypeOffset = 1;
        private const int LowOffset = IdentityTypeOffset + sizeof(ulong);
        private const int HighOffset = LowOffset + sizeof(ulong);

        internal static long PayloadLength(uint count, uint piCount) => HeaderSize +
            piCount * (long)SaveFormatConstants.EntityTableEntrySizeWithPi +
            (count - (long)piCount) * SaveFormatConstants.EntityTableEntrySizeWithoutPi;

        internal static void WriteHeader(byte* bytes, uint count, uint piCount)
        {
            CanonicalFormat.WriteU32(bytes, count);
            CanonicalFormat.WriteU32(bytes + sizeof(uint), piCount);
        }

        internal static void ReadHeader(byte* bytes, out uint count, out uint piCount)
        {
            count = CanonicalFormat.ReadU32(bytes);
            piCount = CanonicalFormat.ReadU32(bytes + sizeof(uint));
        }

        internal static int WriteRow(byte* row, in StoredPersistentId id, uint logicalId, byte exists, byte stateMarker)
        {
            row[0] = (byte)id.Kind;
            if (id.IsValid)
            {
                CanonicalFormat.WriteU64(row + IdentityTypeOffset, id.IdentityType);
                CanonicalFormat.WriteU64(row + LowOffset, id.Low);
                CanonicalFormat.WriteU64(row + HighOffset, id.High);
            }
            else CanonicalFormat.WriteU32(row + IdentityTypeOffset, logicalId);

            int size = RowSize(id.IsValid);
            row[size - 2] = exists;
            row[size - 1] = stateMarker;
            return size;
        }

        internal static bool TryReadRow(byte* bytes, ref int cursor, int end, out StoredPersistentId id,
            out uint logicalId, out byte exists, out byte stateMarker)
        {
            id = default;
            logicalId = 0;
            exists = 0;
            stateMarker = 0;
            if ((uint)cursor >= (uint)end) return false;
            var row = bytes + cursor;
            byte kind = row[0];
            int size = RowSize(kind != 0);
            if (end - cursor < size || kind > (byte)StoredPersistentIdKind.AutoAssigned) return false;
            if (kind == 0) logicalId = CanonicalFormat.ReadU32(row + IdentityTypeOffset);
            else id = new StoredPersistentId((StoredPersistentIdKind)kind, CanonicalFormat.ReadU64(row + IdentityTypeOffset),
                CanonicalFormat.ReadU64(row + LowOffset), CanonicalFormat.ReadU64(row + HighOffset));

            exists = row[size - 2];
            stateMarker = row[size - 1];
            cursor += size;
            return true;
        }

        private static int RowSize(bool hasPi) => hasPi
            ? SaveFormatConstants.EntityTableEntrySizeWithPi : SaveFormatConstants.EntityTableEntrySizeWithoutPi;
    }
}
