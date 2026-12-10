namespace ECSave.Codec.Format
{
    internal static unsafe class BaseSourceFormat
    {
        internal const int HeaderSize = 4 * sizeof(uint);
        internal const int SceneGuidSize = 16;
        internal const int LegacySceneRowSize = 34;
        internal const int InstanceSceneRowSize = LegacySceneRowSize + sizeof(ulong);
        internal const int SourceRowSize = 25;

        internal static int SceneRowSize(bool instanceScoped) =>
            instanceScoped ? InstanceSceneRowSize : LegacySceneRowSize;

        internal static int StateOffset(bool instanceScoped) =>
            instanceScoped ? SceneGuidSize + sizeof(ulong) : SceneGuidSize;

        internal static byte* SceneRow(byte* bytes, int offset, long index, bool instanceScoped) =>
            bytes + offset + index * SceneRowSize(instanceScoped);

        internal static ulong SceneInstanceKey(byte* row, bool instanceScoped) =>
            instanceScoped ? CanonicalFormat.ReadU64(row + SceneGuidSize) : 0;
    }
}
