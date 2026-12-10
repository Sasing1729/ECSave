using System;
using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;

namespace ECSave.Editor
{
    internal sealed class SaveDataInspectionInputException : IOException
    {
        internal bool NeedsKey { get; }

        internal SaveDataInspectionInputException(string message, bool needsKey = false) : base(message) =>
            NeedsKey = needsKey;
    }

    internal static class SaveDataInspectionInput
    {
        internal static Stream Open(Func<Stream> openRead, byte[] key)
        {
            Stream source = null;
            try
            {
                source = openRead() ?? throw new IOException("The selected file could not be opened.");
                byte[] prefix = ReadPrefix(source);
                if (prefix.Length != sizeof(uint) ||
                    BinaryPrimitives.ReadUInt32LittleEndian(prefix) != SaveEncryptionRecords.Magic)
                {
                    if (key != null)
                        throw new SaveDataInspectionInputException("The file changed. Select it again.");
                    return new EncryptedSaveReadStream(source, null, prefix);
                }

                byte[] header = ReadEncryptionHeader(source, prefix);
                if (key == null)
                    throw new SaveDataInspectionInputException(
                        "Encrypted ECSave file. Enter the key to authenticate and inspect its contents.", needsKey: true);

                var records = new SaveEncryptionRecords(header, key);
                try { return new EncryptedSaveReadStream(source, records, null); }
                catch
                {
                    records.Dispose();
                    throw;
                }
            }
            catch
            {
                try { source?.Dispose(); }
                catch { }
                throw;
            }
            finally
            {
                if (key != null) CryptographicOperations.ZeroMemory(key);
            }
        }

        private static byte[] ReadPrefix(Stream source)
        {
            byte[] prefix = new byte[sizeof(uint)];
            int length = 0;
            while (length < prefix.Length)
            {
                int count = source.Read(prefix, length, prefix.Length - length);
                if (count == 0) break;
                length += count;
            }
            if (length < prefix.Length) Array.Resize(ref prefix, length);
            return prefix;
        }

        private static byte[] ReadEncryptionHeader(Stream source, byte[] prefix)
        {
            var header = new byte[SaveEncryptionRecords.HeaderSize];
            prefix.CopyTo(header, 0);
            try
            {
                int profileOffset = prefix.Length;
                SaveEncryptionRecords.ReadExactly(source, header, profileOffset, 1);
                byte profile = header[profileOffset];
                if (!SaveEncryptionRecords.SupportsProfile(profile))
                    throw new SaveDataInspectionInputException(
                        $"Encrypted ECSave file uses unsupported profile {profile}. Open it with a compatible ECSave Inspector.");
                SaveEncryptionRecords.ReadExactly(source, header, profileOffset + 1, header.Length - profileOffset - 1);
                return header;
            }
            catch (EndOfStreamException)
            {
                throw new SaveDataInspectionInputException("The encrypted ECSave header is incomplete. Restore an intact copy.");
            }
        }

        internal static bool TryReadKey(string text, out byte[] key)
        {
            key = null;
            if (text?.Length != 64) return false;
            byte[] decoded = new byte[32];
            for (int index = 0; index < decoded.Length; index++)
            {
                int high = HexDigit(text[index * 2]);
                int low = HexDigit(text[index * 2 + 1]);
                if (high < 0 || low < 0)
                {
                    CryptographicOperations.ZeroMemory(decoded);
                    return false;
                }
                decoded[index] = (byte)((high << 4) | low);
            }
            key = decoded;
            return true;
        }

        private static int HexDigit(char digit)
        {
            if (digit >= '0' && digit <= '9') return digit - '0';
            int letter = (digit | 0x20) - 'a';
            return (uint)letter < 6u ? letter + 10 : -1;
        }
    }
}
