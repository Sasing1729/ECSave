using System;

namespace ECSave
{
    public enum StoredPersistentIdKind : byte { Explicit = 1, Derived = 2, AutoAssigned = 3 }

    /// <summary>E-32 2.6。unmanaged。等値性は Kind・IdentityType・Low・High の完全一致。</summary>
    public readonly struct StoredPersistentId : IEquatable<StoredPersistentId>, IComparable<StoredPersistentId>
    {
        public StoredPersistentIdKind Kind { get; }
        public ulong IdentityType { get; }
        public ulong Low { get; }
        public ulong High { get; }

        public bool IsValid => Kind != 0;   // default は無効

        internal StoredPersistentId(StoredPersistentIdKind kind, ulong identityType, ulong low, ulong high)
        {
            Kind = kind; IdentityType = identityType; Low = low; High = high;
        }

        /// <summary>T は unmanaged かつ 16 バイト以下で、DeclareIdentity により TypeKey が登録済みであること。</summary>
        public static unsafe StoredPersistentId FromExplicit<T>(T value) where T : unmanaged
        {
            int size = sizeof(T);
            if (size > 16) throw new ArgumentException(typeof(T) + " is larger than 16 bytes");
            if (!IdentityTypeTable.TryGet<T>(out ulong typeKey))
                throw new ArgumentException(typeof(T) + " is not declared by DeclareIdentity");

            byte* buf = stackalloc byte[16];
            for (int i = 0; i < 16; i++) buf[i] = 0;
            Buffer.MemoryCopy(&value, buf, 16, size);
            ulong lo = 0, hi = 0;
            for (int i = 7; i >= 0; i--) { lo = (lo << 8) | buf[i]; hi = (hi << 8) | buf[8 + i]; }
            return new StoredPersistentId(StoredPersistentIdKind.Explicit, typeKey, lo, hi);
        }

        public bool Equals(StoredPersistentId o) => Kind == o.Kind && IdentityType == o.IdentityType && Low == o.Low && High == o.High;
        public override bool Equals(object obj) => obj is StoredPersistentId p && Equals(p);
        public override int GetHashCode()
        {
            unchecked
            {
                int h = (int)Kind;
                h = h * 397 ^ IdentityType.GetHashCode();
                h = h * 397 ^ Low.GetHashCode();
                return h * 397 ^ High.GetHashCode();
            }
        }
        public static bool operator ==(StoredPersistentId a, StoredPersistentId b) => a.Equals(b);
        public static bool operator !=(StoredPersistentId a, StoredPersistentId b) => !a.Equals(b);

        /// <summary>Kind、IdentityType、High、Low の順（E-32 3.1.3）。</summary>
        public int CompareTo(StoredPersistentId o)
        {
            int c = ((byte)Kind).CompareTo((byte)o.Kind); if (c != 0) return c;
            c = IdentityType.CompareTo(o.IdentityType); if (c != 0) return c;
            c = High.CompareTo(o.High); if (c != 0) return c;
            return Low.CompareTo(o.Low);
        }
    }
}
