namespace ECSave.Dod.Validation
{
    /// <summary>Parsed SaveData header values. Offsets refer to the original byte array.</summary>
    internal struct HeaderInfo
    {
        public ushort FormatVersion;
        public ushort GameDataVersion;
        public ushort WorldIdentityLength;
        public ushort SectionCount;
        public int WorldIdentityOffset;
        public int SectionsOffset;
        public int ChecksumOffset;
    }
}
