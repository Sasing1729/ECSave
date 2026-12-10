using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using Unity.Jobs;
using ECSave;
using ECSave.Codec;

namespace ECSave.Dod.Jobs
{
    /// <summary>Maps S2 filter matches into EntityTable-order bits. Schedule once per type.</summary>
    internal struct FilterMatchJob : IJob
    {
        [ReadOnly] public NativeArray<Entity> MatchEntities;
        [ReadOnly] public NativeArray<byte> Exists;
        [NativeDisableParallelForRestriction] public NativeArray<byte> Bits;
        public UnsafeHashMap<Entity, int>.ReadOnly Positions;
        public int EntityOffset;
        public int MatchEntityCount;
        public int BitsOffset;
        public int BitsLength;
        public int TypeIndex;
        [WriteOnly] public NativeArray<int> BitCount;
        public ErrorWriter Errors;

        public void Execute()
        {
            if (EntityOffset < 0 || MatchEntityCount < 0 || (long)EntityOffset + MatchEntityCount > MatchEntities.Length ||
                BitsOffset < 0 || BitsLength < 0 || (long)BitsOffset + BitsLength > Bits.Length ||
                BitsLength != ((long)Exists.Length + 7) / 8 || BitCount.Length == 0)
            {
                if (BitCount.Length != 0) BitCount[0] = -1;
                Errors.Push(StoredErrorCode.SnapshotInconsistent, TypeIndex);
                return;
            }

            for (int i = 0; i < BitsLength; i++) Bits[BitsOffset + i] = 0;
            int bitCount = 0;
            for (int i = 0; i < MatchEntityCount; i++)
            {
                Entity entity = MatchEntities[EntityOffset + i];
                if (entity == Entity.Null || !Positions.TryGetValue(entity, out int entityIndex) ||
                    (uint)entityIndex >= (uint)Exists.Length)
                    continue;
                if (Exists[entityIndex] == 0) continue;

                int byteIndex = BitsOffset + (entityIndex >> 3);
                int mask = 1 << (entityIndex & 7);
                byte previous = Bits[byteIndex];
                if ((previous & mask) == 0)
                {
                    Bits[byteIndex] = (byte)(previous | mask);
                    bitCount++;
                }
            }

            BitCount[0] = bitCount;
        }
    }
}
