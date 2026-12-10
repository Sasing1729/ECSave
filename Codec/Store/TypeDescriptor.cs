using ECSave;

namespace ECSave.Codec.Store
{
    /// <summary>Compiled type metadata consumed by DOD jobs.</summary>
    internal struct TypeDescriptor
    {
        public ulong TypeKey;
        public Bytes16 SchemaHash;
        public TypeKind Kind;
        public TypeFlags Flags;
        public int TypeIndex;
        public int ElementSize;
        public int RuntimeSize;
        public int FieldStart;
        public int FieldCount;
        public int RefStart;
        public int RefCount;
        public int FilterIndex;
        public int KernelIndex;
        internal bool RestoreToExistingSingleton;
        internal Bytes16 SingletonConditionSignature;
    }

    /// <summary>One canonical leaf field in a compiled type.</summary>
    internal struct FieldDescriptor
    {
        public int RuntimeOffset;
        public int CanonicalOffset;
        public ushort Size;
        public byte Code;
        public byte Flags;
    }

    /// <summary>One runtime Entity field, including whether it was explicitly declared as a reference.</summary>
    internal struct EntityRefDescriptor
    {
        public int RuntimeOffset;
        public int CanonicalOffset;
        public bool Declared;
    }

    /// <summary>Ranges into the filter type-index array.</summary>
    internal struct FilterDescriptor
    {
        public int AllStart, AllCount;
        public int AnyStart, AnyCount;
        public int NoneStart, NoneCount;
    }
}
