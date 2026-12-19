using ECSave;
using ECSave.Codec.Format;

namespace ECSave.Dod.Validation
{
    internal static unsafe class SaveHeaderValidator
    {
        internal static bool ReadHeader(byte* data, int length, out HeaderInfo header, out StoredErrorCode error,
            bool requireSupportedFormat = false)
        {
            header = default;
            error = default;
            if (data == null || length < 4 || CanonicalFormat.ReadU32(data) != SaveFormatConstants.MagicSaveData)
            {
                error = StoredErrorCode.BadMagic;
                return false;
            }
            if (length > SaveFormatConstants.MaxUncompressedSize)
            {
                error = StoredErrorCode.LimitExceeded;
                return false;
            }
            if (requireSupportedFormat && length >= SaveDataFrameFormat.VersionPrefixSize &&
                SaveDataFrameFormat.FormatVersion(data) is not (SaveFormatConstants.CoreFormatVersion or
                    SaveFormatConstants.SectionScopedBaseSourceVersion or SaveFormatConstants.InstanceScopedBaseSourceVersion or
                    SaveFormatConstants.ExistingSingletonFormatVersion or SaveFormatConstants.FullRestoreFormatVersion))
            {
                error = StoredErrorCode.UnsupportedFormat;
                return false;
            }
            if (length < SaveFormatConstants.HeaderFixedSize)
            {
                error = StoredErrorCode.BoundsExceeded;
                return false;
            }

            ushort identityLength = SaveDataFrameFormat.WorldIdentityLength(data);
            if (identityLength > SaveFormatConstants.MaxWorldIdentityBytes)
            {
                error = StoredErrorCode.LimitExceeded;
                return false;
            }

            int sectionsOffset = SaveDataFrameFormat.SectionsOffset(identityLength);
            if (length < sectionsOffset)
            {
                error = StoredErrorCode.BoundsExceeded;
                return false;
            }
            ushort sectionCount = SaveDataFrameFormat.SectionCount(data, identityLength);
            if (sectionCount == 0)
            {
                error = StoredErrorCode.SectionMalformed;
                return false;
            }

            header = new HeaderInfo
            {
                FormatVersion = SaveDataFrameFormat.FormatVersion(data),
                GameDataVersion = SaveDataFrameFormat.GameDataVersion(data),
                WorldIdentityLength = identityLength,
                SectionCount = sectionCount,
                WorldIdentityOffset = SaveDataFrameFormat.WorldIdentityOffset,
                SectionsOffset = sectionsOffset,
                ChecksumOffset = SaveDataFrameFormat.ChecksumOffset(identityLength),
            };
            return true;
        }

        internal static bool ValidateChecksum(byte* data, int length, in HeaderInfo header,
            byte* scratch, out StoredErrorCode error)
        {
            error = default;
            if (data == null || length < SaveFormatConstants.HeaderFixedSize ||
                header.ChecksumOffset < 0 || header.ChecksumOffset > length - 4)
            {
                error = StoredErrorCode.BoundsExceeded;
                return false;
            }

            if (!Checksum.TryCompute(new Xxh3Hasher(), data, length, header.ChecksumOffset, scratch, out uint actual))
            {
                error = StoredErrorCode.LimitExceeded;
                return false;
            }
            uint expected = CanonicalFormat.ReadU32(data + header.ChecksumOffset);
            if (actual != expected)
            {
                error = StoredErrorCode.BadChecksum;
                return false;
            }
            return true;
        }
    }
}
