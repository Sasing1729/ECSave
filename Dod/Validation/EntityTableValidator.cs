using ECSave;
using ECSave.Codec.Format;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;

namespace ECSave.Dod.Validation
{
    internal static unsafe class EntityTableValidator
    {
        internal static bool ValidateEntityTable(NativeArray<byte> data, NativeArray<SectionEntry> sections,
            in ValidationBounds bounds, ValidationScratch scratch, out uint derivedCount, out StoredErrorCode error,
            NativeArray<SavedEntityRecord> rows = default)
        {
            error = default;
            derivedCount = 0;
            long requiredBitBytes = (bounds.EntityCount + 7L) / 8L;
            if (!data.IsCreated || !sections.IsCreated || bounds.EntityCount < 0 || bounds.PiCount < 0 ||
                (rows.Length != 0 && rows.Length != bounds.EntityCount) ||
                requiredBitBytes > int.MaxValue || scratch.EntityBits.Length != requiredBitBytes ||
                (requiredBitBytes > 0 && !scratch.EntityBits.IsCreated))
            {
                error = StoredErrorCode.BoundsExceeded;
                return false;
            }

            int tableIndex = -1;
            for (int i = 0; i < sections.Length; i++)
                if (sections[i].Kind == (ushort)SectionKind.EntityTable) { tableIndex = i; break; }
            if (tableIndex < 0)
            {
                error = StoredErrorCode.SectionMalformed;
                return false;
            }

            for (int i = 0; i < scratch.EntityBits.Length; i++) scratch.EntityBits[i] = 0;
            SectionEntry table = sections[tableIndex];
            if (table.PayloadOffset < 0 || table.Length < EntityTableFormat.HeaderSize || table.PayloadOffset > data.Length - table.Length)
            {
                error = StoredErrorCode.BoundsExceeded;
                return false;
            }
            byte* bytes = (byte*)NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(data);
            int cursor = table.PayloadOffset + EntityTableFormat.HeaderSize;
            int piIndex = 0;
            uint logicalEntityId = 0;
            bool sawEntityWithoutPi = false;
            StoredPersistentId previousPi = default;
            bool hasPreviousPi = false;

            for (int entityIndex = 0; entityIndex < bounds.EntityCount; entityIndex++)
            {
                if (!SavedEntityRecord.TryRead(bytes, ref cursor, table.PayloadOffset + table.Length, out var record))
                {
                    error = StoredErrorCode.SectionMalformed;
                    return false;
                }
                if (rows.Length != 0) rows[entityIndex] = record;
                var id = record.Id;
                byte exists = record.Exists;
                byte stateMarker = record.StateMarker;
                var kind = id.Kind;
                if (kind == StoredPersistentIdKind.Derived) derivedCount++;
                if (!id.IsValid)
                {
                    sawEntityWithoutPi = true;
                    if (record.LogicalId != logicalEntityId++ || exists != 1 || stateMarker != 0)
                    {
                        error = StoredErrorCode.SectionMalformed;
                        return false;
                    }
                }
                else
                {
                    if (sawEntityWithoutPi)
                    {
                        error = StoredErrorCode.SectionMalformed;
                        return false;
                    }
                    if (exists > 1 || (kind != StoredPersistentIdKind.Explicit && id.IdentityType != 0) ||
                        (kind == StoredPersistentIdKind.Explicit && id.IdentityType == 0) ||
                        stateMarker != (kind == StoredPersistentIdKind.Derived ? 1 : 0))
                    {
                        error = StoredErrorCode.SectionMalformed;
                        return false;
                    }
                    int order = hasPreviousPi ? previousPi.CompareTo(id) : -1;
                    if (order == 0)
                    {
                        error = StoredErrorCode.PiDuplicate;
                        return false;
                    }
                    if (order > 0)
                    {
                        error = StoredErrorCode.SectionMalformed;
                        return false;
                    }
                    previousPi = id;
                    hasPreviousPi = true;
                    if (piIndex >= bounds.PiCount)
                    {
                        error = StoredErrorCode.SectionMalformed;
                        return false;
                    }
                    piIndex++;
                }

                if (exists != 0)
                    scratch.EntityBits[entityIndex >> 3] |= (byte)(1 << (entityIndex & 7));
            }

            if (cursor != table.PayloadOffset + table.Length || piIndex != bounds.PiCount)
            {
                error = StoredErrorCode.SectionMalformed;
                return false;
            }
            return true;
        }
    }
}
