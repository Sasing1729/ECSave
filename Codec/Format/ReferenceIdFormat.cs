namespace ECSave.Codec.Format
{
    /// <summary>参照識別子（E-32 3.1.5）：0 = Entity.Null、1 = SaveData にない、n ≥ 2 = EntityTable の位置 n − 2。</summary>
    public static unsafe class ReferenceIdFormat
    {
        public const uint Null = 0, NotInSaveData = 1, IndexBase = 2;

        /// <summary>entityIndex は 0 以上（EntityTable の位置）。</summary>
        public static uint FromEntityIndex(int entityIndex) { return unchecked((uint)entityIndex) + IndexBase; }

        public static bool IsInRange(uint id, int entityCount)
        {
            if (id < IndexBase) return true;                       // 0 と 1
            return entityCount > 0 && (id - IndexBase) < (uint)entityCount;
        }

        /// <summary>id が EntityTable のエントリを指す場合に true。0・1・範囲外は false。</summary>
        public static bool TryGetEntityIndex(uint id, int entityCount, out int entityIndex)
        {
            if (id >= IndexBase && entityCount > 0 && (id - IndexBase) < (uint)entityCount)
            {
                entityIndex = (int)(id - IndexBase);
                return true;
            }
            entityIndex = -1;
            return false;
        }
    }
}
