using System.Collections.Generic;
using ECSave.Application.Pipeline;
using ECSave.Application.Registry;
using ECSave.Codec.Format;
using ECSave.Dod.Store;

namespace ECSave.Application.Save
{
    internal sealed class SaveSingletonBindings
    {
        private readonly SortedDictionary<int, List<ulong>> _groups = new SortedDictionary<int, List<ulong>>();
        private int _typeCount;

        internal long PayloadLength => SingletonBindingsFormat.HeaderSize +
            (long)_groups.Count * SingletonBindingsFormat.GroupHeaderSize + (long)_typeCount * SingletonBindingsFormat.TypeKeySize;

        internal static SaveSingletonBindings Plan(in IndexedSaveSnapshot snapshot, in CompiledRegistryView registry)
        {
            SaveSingletonBindings result = null;
            for (int index = 0; index < registry.TypeCount; index++)
            {
                var type = registry.Types[index];
                if (!type.RestoreToExistingSingleton) continue;

                var captured = snapshot.Data.Types[index];
                if (type.Kind != TypeKind.Component || captured.EntityCount != 1 ||
                    !snapshot.Table.Positions.TryGetValue(snapshot.Data.Entities[captured.EntityOffset], out int entityIndex) ||
                    (uint)entityIndex >= (uint)snapshot.Table.Exists.Length || snapshot.Table.Exists[entityIndex] == 0)
                    throw new PipelineFailureException(StoredErrorCode.SnapshotInconsistent);

                result ??= new SaveSingletonBindings();
                if (!result._groups.TryGetValue(entityIndex, out var keys))
                {
                    keys = new List<ulong>();
                    result._groups.Add(entityIndex, keys);
                }
                keys.Add(type.TypeKey);
                result._typeCount++;
            }
            return result;
        }

        internal unsafe void Write(byte* payload, in CompiledRegistryView registry)
        {
            SingletonBindingsFormat.WriteHeader(payload, (uint)_groups.Count);
            byte* cursor = payload + SingletonBindingsFormat.HeaderSize;
            foreach (var group in _groups)
            {
                if (!SingletonRestoreSignature.TryForGroup(group.Value, in registry, out var signature))
                    throw new PipelineFailureException(StoredErrorCode.SnapshotInconsistent);
                SingletonBindingsFormat.WriteGroupHeader(cursor, (uint)group.Key, (uint)group.Value.Count, in signature);
                cursor += SingletonBindingsFormat.GroupHeaderSize;
                foreach (ulong key in group.Value)
                {
                    CanonicalFormat.WriteU64(cursor, key);
                    cursor += SingletonBindingsFormat.TypeKeySize;
                }
            }
        }
    }
}
