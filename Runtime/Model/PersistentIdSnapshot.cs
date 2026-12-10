using Unity.Collections;

namespace ECSave
{
    public readonly struct PersistentIdSnapshot
    {
        public NativeArray<PersistentIdSnapshotEntry>.ReadOnly Entries { get; }

        internal PersistentIdSnapshot(NativeArray<PersistentIdSnapshotEntry>.ReadOnly entries) => Entries = entries;
    }

    public readonly struct PersistentIdSnapshotEntry
    {
        public PersistentId Id { get; }
        public bool Exists { get; }

        internal PersistentIdSnapshotEntry(StoredPersistentId id, bool exists)
        {
            Id = new PersistentId(id);
            Exists = exists;
        }
    }
}
