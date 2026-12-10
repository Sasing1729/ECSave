using ECSave.EcsGateway.Unmanaged;
using Unity.Collections;
using Unity.Entities;

namespace ECSave.EcsGateway.Managed
{
    internal enum PrefabMemberError : byte { None, InvalidRoot, MissingKey, DuplicateKey, MembersMismatch }

    internal readonly struct PrefabMemberMatch
    {
        internal readonly Entity Prefab;
        internal readonly Entity Instance;
        internal readonly ulong Key;

        internal PrefabMemberMatch(Entity prefab, Entity instance, ulong key)
        {
            Prefab = prefab;
            Instance = instance;
            Key = key;
        }
    }

    internal static class PrefabMemberMatching
    {
        internal static PrefabMemberError Match(EntityManager manager, Entity prefabRoot, Entity instanceRoot,
            NativeList<PrefabMemberMatch> matches, out Entity invalidMember)
        {
            matches.Clear();
            invalidMember = prefabRoot;
            if (!manager.Exists(prefabRoot) || !manager.HasComponent<Prefab>(prefabRoot))
                return PrefabMemberError.InvalidRoot;
            invalidMember = instanceRoot;
            if (!manager.Exists(instanceRoot) || manager.HasComponent<Prefab>(instanceRoot))
                return PrefabMemberError.InvalidRoot;

            var prefabGroup = ReadGroup(manager, prefabRoot);
            var instanceGroup = ReadGroup(manager, instanceRoot);
            int memberCount = prefabGroup.IsCreated ? prefabGroup.Length : 1;
            if (memberCount == 0 || memberCount != (instanceGroup.IsCreated ? instanceGroup.Length : 1))
                return PrefabMemberError.MembersMismatch;

            using var byKey = new NativeHashMap<ulong, Entity>(memberCount, Allocator.Temp);
            for (int i = 0; i < memberCount; i++)
            {
                var member = prefabGroup.IsCreated ? prefabGroup[i].Value : prefabRoot;
                invalidMember = member;
                if (!TryReadKey(manager, member, out ulong key)) return PrefabMemberError.MissingKey;
                if (!byKey.TryAdd(key, member))
                    return PrefabMemberError.DuplicateKey;
            }

            using var matchedKeys = new NativeHashSet<ulong>(memberCount, Allocator.Temp);
            using var validated = new NativeList<PrefabMemberMatch>(memberCount, Allocator.Temp);
            bool matchedRoot = false;
            for (int i = 0; i < memberCount; i++)
            {
                var member = instanceGroup.IsCreated ? instanceGroup[i].Value : instanceRoot;
                invalidMember = member;
                if (!TryReadKey(manager, member, out ulong key)) return PrefabMemberError.MissingKey;
                if (!matchedKeys.Add(key)) return PrefabMemberError.DuplicateKey;
                if (!byKey.TryGetValue(key, out var prefabMember)) return PrefabMemberError.MembersMismatch;
                if ((member == instanceRoot) != (prefabMember == prefabRoot))
                    return PrefabMemberError.MembersMismatch;

                matchedRoot |= member == instanceRoot;
                validated.Add(new PrefabMemberMatch(prefabMember, member, key));
            }
            invalidMember = instanceRoot;
            if (!matchedRoot) return PrefabMemberError.MembersMismatch;

            matches.AddRange(validated.AsArray());
            invalidMember = Entity.Null;
            return PrefabMemberError.None;
        }

        private static DynamicBuffer<LinkedEntityGroup> ReadGroup(EntityManager manager, Entity root) =>
            manager.HasBuffer<LinkedEntityGroup>(root) ? manager.GetBuffer<LinkedEntityGroup>(root, isReadOnly: true) : default;

        private static bool TryReadKey(EntityManager manager, Entity member, out ulong key)
        {
            key = default;
            if (!manager.Exists(member) || !manager.HasComponent<ECSaveSourceKey>(member)) return false;
            key = manager.GetComponentData<ECSaveSourceKey>(member).Value;
            return true;
        }
    }
}
