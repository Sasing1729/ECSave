namespace ECSave.Codec.Format
{
    internal static unsafe class SaveDataFrameFormat
    {
        private const int FormatVersionOffset = sizeof(uint);
        private const int GameDataVersionOffset = FormatVersionOffset + sizeof(ushort);
        private const int IdentityLengthOffset = GameDataVersionOffset + sizeof(ushort);
        internal const int WorldIdentityOffset = IdentityLengthOffset + sizeof(ushort);
        internal const int VersionPrefixSize = FormatVersionOffset + sizeof(ushort);

        private static int SectionCountOffset(int identityLength) => WorldIdentityOffset + identityLength;
        internal static int ChecksumOffset(int identityLength) => SectionCountOffset(identityLength) + sizeof(ushort);
        internal static int SectionsOffset(int identityLength) => ChecksumOffset(identityLength) + sizeof(uint);

        internal static ushort FormatVersion(byte* bytes) => CanonicalFormat.ReadU16(bytes + FormatVersionOffset);
        internal static ushort GameDataVersion(byte* bytes) => CanonicalFormat.ReadU16(bytes + GameDataVersionOffset);
        internal static ushort WorldIdentityLength(byte* bytes) => CanonicalFormat.ReadU16(bytes + IdentityLengthOffset);
        internal static ushort SectionCount(byte* bytes, int identityLength) =>
            CanonicalFormat.ReadU16(bytes + SectionCountOffset(identityLength));

        internal static void WriteHeader(byte* bytes, ushort formatVersion, ushort gameDataVersion,
            byte* identity, ushort identityLength, ushort sectionCount)
        {
            CanonicalFormat.WriteU32(bytes, SaveFormatConstants.MagicSaveData);
            CanonicalFormat.WriteU16(bytes + FormatVersionOffset, formatVersion);
            CanonicalFormat.WriteU16(bytes + GameDataVersionOffset, gameDataVersion);
            CanonicalFormat.WriteU16(bytes + IdentityLengthOffset, identityLength);
            if (identityLength != 0) CanonicalFormat.CopyBlock(bytes + WorldIdentityOffset, identity, identityLength);
            CanonicalFormat.WriteU16(bytes + SectionCountOffset(identityLength), sectionCount);
            CanonicalFormat.WriteU32(bytes + ChecksumOffset(identityLength), 0);
        }

        internal static void ReadSectionFrame(byte* bytes, out ushort kind, out uint length)
        {
            kind = CanonicalFormat.ReadU16(bytes);
            length = CanonicalFormat.ReadU32(bytes + sizeof(ushort));
        }

        internal static void WriteSectionFrame(byte* bytes, SectionKind kind, uint length)
        {
            CanonicalFormat.WriteU16(bytes, (ushort)kind);
            CanonicalFormat.WriteU32(bytes + sizeof(ushort), length);
        }
    }
}
