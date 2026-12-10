namespace ECSave.Dod.Store
{
    internal readonly struct RecordedBaseValue
    {
        internal readonly ulong EntityKey, TypeKey;
        internal readonly int ElementCount;
        internal readonly byte EnableState;
        internal readonly int Offset, Length;

        internal RecordedBaseValue(ulong entityKey, ulong typeKey, int elementCount, byte enableState,
            int offset, int length)
        {
            EntityKey = entityKey;
            TypeKey = typeKey;
            ElementCount = elementCount;
            EnableState = enableState;
            Offset = offset;
            Length = length;
        }
    }
}
