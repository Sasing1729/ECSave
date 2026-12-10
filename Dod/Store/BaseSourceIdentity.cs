using ECSave.Codec.Format;

namespace ECSave.Dod.Store
{
    internal static unsafe class BaseSourceIdentity
    {
        internal static StoredPersistentId SubSceneMember(Bytes16 sceneGuid, ulong instanceKey, ulong memberKey)
            => Member(0, sceneGuid, instanceKey, memberKey);

        internal static StoredPersistentId PrefabMember(Bytes16 source, ulong instanceKey, ulong memberKey)
            => Member(1, source, instanceKey, memberKey);

        internal static Bytes16 PrefabSource(Bytes16 sceneGuid, ulong rootKey)
        {
            byte* input = stackalloc byte[30];
            WriteDomain(input, (byte)'P');
            CanonicalFormat.WriteU64(input + 6, sceneGuid.Low);
            CanonicalFormat.WriteU64(input + 14, sceneGuid.High);
            CanonicalFormat.WriteU64(input + 22, rootKey);
            new Xxh3PiHasher().Hash128(input, 30, out ulong low, out ulong high);
            return new Bytes16(low, high);
        }

        private static StoredPersistentId Member(byte kind, Bytes16 source, ulong instanceKey, ulong memberKey)
        {
            byte* input = stackalloc byte[39];
            WriteDomain(input, (byte)'S');
            input[6] = kind;
            CanonicalFormat.WriteU64(input + 7, source.Low);
            CanonicalFormat.WriteU64(input + 15, source.High);
            CanonicalFormat.WriteU64(input + 23, instanceKey);
            CanonicalFormat.WriteU64(input + 31, memberKey);
            new Xxh3PiHasher().Hash128(input, 39, out ulong low, out ulong high);
            return new StoredPersistentId(StoredPersistentIdKind.Derived, 0, low, high);
        }

        private static void WriteDomain(byte* input, byte category)
        {
            input[0] = (byte)'E';
            input[1] = (byte)'C';
            input[2] = (byte)'S';
            input[3] = (byte)'B';
            input[4] = category;
            input[5] = (byte)'1';
        }
    }
}
