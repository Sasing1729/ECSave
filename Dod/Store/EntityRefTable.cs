using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using ECSave.Codec.Format;

namespace ECSave.Dod.Store
{
    internal enum EntityRefFailure : byte
    {
        None = 0,
        NotInSaveData = 1,
        DoesNotExist = 2,
        InvalidEntityIndex = 3,
    }

    /// <summary>
    /// Resolved Load targets indexed by the EntityIndex stored in SaveData. Entries are
    /// populated from validated L4 mappings and A1-created entities; unavailable targets
    /// are represented by Entity.Null before the table is handed to jobs.
    /// </summary>
    internal readonly struct EntityRefTable
    {
        public readonly NativeArray<Entity>.ReadOnly RuntimeEntities;
        public readonly NativeArray<byte>.ReadOnly Exists;

        public EntityRefTable(NativeArray<Entity>.ReadOnly runtimeEntities, NativeArray<byte>.ReadOnly exists)
        {
            RuntimeEntities = runtimeEntities;
            Exists = exists;
        }

        public bool TryResolve(uint referenceId, out Entity entity, out EntityRefFailure failure)
        {
            entity = Entity.Null;
            failure = EntityRefFailure.None;
            if (referenceId == ReferenceIdFormat.Null) return true;
            if (referenceId == ReferenceIdFormat.NotInSaveData)
            {
                failure = EntityRefFailure.NotInSaveData;
                return false;
            }

            if (!ReferenceIdFormat.TryGetEntityIndex(referenceId, RuntimeEntities.Length, out int entityIndex) ||
                entityIndex >= Exists.Length)
            {
                failure = EntityRefFailure.InvalidEntityIndex;
                return false;
            }

            if (Exists[entityIndex] == 0)
            {
                failure = EntityRefFailure.DoesNotExist;
                return false;
            }

            entity = RuntimeEntities[entityIndex];
            if (entity == Entity.Null)
            {
                failure = EntityRefFailure.DoesNotExist;
                return false;
            }
            return true;
        }
    }

    internal struct EntityRefWarningRecord
    {
        public int TypeIndex;
        public int RefOrdinal;
        public int SourceEntityIndex;
        public uint ReferenceId;
        public EntityRefFailure Failure;
    }

    /// <summary>Fixed-capacity warning storage written by parallel apply jobs.</summary>
    internal unsafe struct EntityRefWarningBuffer
    {
        public const int Capacity = 4096;
        internal EntityRefWarningRecord* Records;
        internal int* Count;
        internal int* DroppedCount;

        public int WrittenCount => Count == null ? 0 : *Count < Capacity ? *Count : Capacity;
        public int Dropped => DroppedCount == null ? 0 : *DroppedCount;

        public void Reset()
        {
            if (Count != null) *Count = 0;
            if (DroppedCount != null) *DroppedCount = 0;
        }

        internal bool TryWrite(in EntityRefWarningRecord record)
        {
            if (Count == null || DroppedCount == null) return false;
            int index = new UnsafeAtomicCounter32(Count).Add(1);
            if (Records == null || (uint)index >= Capacity)
            {
                new UnsafeAtomicCounter32(DroppedCount).Add(1);
                return false;
            }
            Records[index] = record;
            return true;
        }
    }

    internal unsafe struct EntityRefWarningWriter
    {
        [NativeDisableUnsafePtrRestriction]
        private EntityRefWarningBuffer* _buffer;

        internal EntityRefWarningWriter(EntityRefWarningBuffer* buffer) { _buffer = buffer; }

        public void Push(int typeIndex, int refOrdinal, int sourceEntityIndex, uint referenceId, EntityRefFailure failure)
        {
            if (_buffer == null || failure == EntityRefFailure.None) return;
            _buffer->TryWrite(new EntityRefWarningRecord
            {
                TypeIndex = typeIndex,
                RefOrdinal = refOrdinal,
                SourceEntityIndex = sourceEntityIndex,
                ReferenceId = referenceId,
                Failure = failure,
            });
        }
    }
}
