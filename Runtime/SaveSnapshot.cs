using System;

namespace ECSave
{
    public static class SaveSnapshot
    {
        public static SnapshotHandle Create(SaveSystem system)
        {
            if (system == null) throw new ArgumentNullException(nameof(system));
            return new SnapshotHandle(system.Lifetime);
        }
    }
}
