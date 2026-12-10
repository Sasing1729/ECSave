using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;

namespace ECSave.Dod.Store
{
    internal struct EntityTable
    {
        internal NativeArray<byte> Kind;
        internal NativeArray<ulong> IdentityType;
        internal NativeArray<ulong> Low;
        internal NativeArray<ulong> High;
        internal NativeArray<uint> LogicalEntityId;
        internal NativeArray<byte> Exists;
        internal NativeArray<byte> StateMarker;
        internal NativeArray<Entity> Source;
        internal UnsafeHashMap<Entity, int>.ReadOnly Positions;
        internal int PiCount;
    }
}
