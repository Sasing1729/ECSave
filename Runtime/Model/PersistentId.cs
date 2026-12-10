using System;

namespace ECSave
{
    public enum PersistentIdKind : byte
    {
        Explicit = (byte)StoredPersistentIdKind.Explicit,
        Derived = (byte)StoredPersistentIdKind.Derived,
        AutoAssigned = (byte)StoredPersistentIdKind.AutoAssigned
    }

    public readonly struct PersistentId : IEquatable<PersistentId>, IComparable<PersistentId>
    {
        private readonly StoredPersistentId _value;

        public PersistentIdKind Kind => (PersistentIdKind)_value.Kind;
        public ulong IdentityType => _value.IdentityType;
        public ulong Low => _value.Low;
        public ulong High => _value.High;
        public bool IsValid => _value.IsValid;

        internal PersistentId(PersistentIdKind kind, ulong identityType, ulong low, ulong high)
            : this(new StoredPersistentId((StoredPersistentIdKind)kind, identityType, low, high)) { }

        internal PersistentId(StoredPersistentId value) => _value = value;
        internal StoredPersistentId StoredValue => _value;

        public static PersistentId FromExplicit<T>(T value) where T : unmanaged =>
            new PersistentId(StoredPersistentId.FromExplicit(value));

        public bool Equals(PersistentId other) => _value.Equals(other._value);
        public override bool Equals(object obj) => obj is PersistentId other && Equals(other);
        public override int GetHashCode() => _value.GetHashCode();
        public int CompareTo(PersistentId other) => _value.CompareTo(other._value);
        public static bool operator ==(PersistentId left, PersistentId right) => left.Equals(right);
        public static bool operator !=(PersistentId left, PersistentId right) => !left.Equals(right);
    }
}
