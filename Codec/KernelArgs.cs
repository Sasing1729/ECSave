using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using ECSave;
using ECSave.Codec.Format;
using ECSave.Codec.Store;

namespace ECSave.Codec
{
    /// <summary>Read-only mapping from runtime entities to SaveData reference identifiers.</summary>
    public unsafe struct EntityIdMap
    {
        internal UnsafeHashMap<Entity, int>.ReadOnly Positions;
        internal UnsafeHashMap<int, TypeDescriptor>.ReadOnly DescriptorsByTypeIndex;
        internal NativeArray<EntityRefDescriptor>.ReadOnly References;

        public uint Resolve(Entity entity)
        {
            if (entity == Entity.Null) return ReferenceIdFormat.Null;
            if (!Positions.TryGetValue(entity, out int index) || index < 0)
                return ReferenceIdFormat.NotInSaveData;
            return ReferenceIdFormat.FromEntityIndex(index);
        }

        /// <summary>Resolves an explicitly declared Entity field; undeclared fields are always encoded as null.</summary>
        public uint ResolveField(int typeIndex, int refOrdinal, Entity entity)
        {
            if (refOrdinal < 0 || !DescriptorsByTypeIndex.TryGetValue(typeIndex, out var descriptor))
                return ReferenceIdFormat.Null;
            if ((uint)refOrdinal >= (uint)descriptor.RefCount) return ReferenceIdFormat.Null;
            var referenceIndex = descriptor.RefStart + refOrdinal;
            if ((uint)referenceIndex >= (uint)References.Length || !References[referenceIndex].Declared)
                return ReferenceIdFormat.Null;
            return Resolve(entity);
        }
    }

    /// <summary>Arguments passed to a generated row encoder.</summary>
    public unsafe struct KernelEncodeArgs
    {
        public byte* Source;
        public byte* Destination;
        public int Count, TypeIndex, RowOffset;
        public EntityIdMap Ids;
    }

    /// <summary>Arguments passed to a generated row decoder.</summary>
    public unsafe struct KernelDecodeArgs
    {
        public byte* Source, Destination;
        public int Count, TypeIndex, RowOffset;
        public FixedValueRepairPolicy Repair;
        public RepairWriter Repairs;
    }
}
