namespace ECSave.Application.Registry
{
    internal readonly struct SingletonConditionApproval
    {
        internal readonly string Scope;
        internal readonly Bytes16 Saved, Current;

        internal SingletonConditionApproval(string scope, Bytes16 saved, Bytes16 current)
        {
            Scope = scope;
            Saved = saved;
            Current = current;
        }
    }

    internal readonly struct LegacySingletonApproval
    {
        internal readonly string Scope;
        internal readonly ulong TypeKey;
        internal readonly ushort GameDataVersion;
        internal readonly string WorldIdentity;
        internal readonly string FrameSha256;
        internal readonly int? EntityIndex;
        internal readonly Bytes16 ConditionSignature;

        internal LegacySingletonApproval(string scope, ulong typeKey, ushort gameDataVersion, string worldIdentity,
            string frameSha256, int? entityIndex, Bytes16 conditionSignature)
        {
            Scope = scope;
            TypeKey = typeKey;
            GameDataVersion = gameDataVersion;
            WorldIdentity = worldIdentity;
            FrameSha256 = frameSha256;
            EntityIndex = entityIndex;
            ConditionSignature = conditionSignature;
        }
    }
}
