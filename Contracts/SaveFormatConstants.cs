namespace ECSave
{
    /// <summary>凍結する形式の定数（21.5.2）。</summary>
    internal static class SaveFormatConstants
    {
        public const uint MagicSaveData = 0x44534345;     // 'E' 'C' 'S' 'D'（リトルエンディアン）
        public const uint MagicCompressed = 0x43534345;   // 'E' 'C' 'S' 'C'
        public const ushort CoreFormatVersion = 1;
        public const ushort SectionScopedBaseSourceVersion = 2;
        public const ushort InstanceScopedBaseSourceVersion = 3;
        public const ushort ExistingSingletonFormatVersion = 4;
        public const ushort FullRestoreFormatVersion = 5;
        public const byte RequireFullRestore = 1;
        public const int HeaderFixedSize = 16;            // 実際の大きさは + WorldIdentityLength
        public const int MaxWorldIdentityBytes = 1024;
        public const int MaxSectionCount = 65535;
        public const int SectionFrameSize = 6;            // SectionKind（2）+ Length（4）
        public const int EntityTableEntrySizeWithPi = 27, EntityTableEntrySizeWithoutPi = 7;
        public const long MaxUncompressedSize = 512L * 1024 * 1024;
        public const int CompressionBlockSize = 1 << 20;
        public const int MaxCompressionRatio = 255;
        public const int CompressedHeaderSize = 13, CompressedBlockHeaderSize = 5;
    }
}
