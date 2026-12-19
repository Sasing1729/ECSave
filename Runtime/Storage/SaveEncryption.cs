using System;
using System.Buffers.Binary;
using System.IO;

namespace ECSave
{
    public static class SaveEncryption
    {
        public static byte[] Encrypt(byte[] data, byte[] key)
        {
            Validate(data, key);
            using var destination = new MemoryStream();
            var header = SaveEncryptionRecords.CreateHeader();
            destination.Write(header, 0, header.Length);
            using var writer = new EncryptedSaveWriteStream(destination, new SaveEncryptionRecords(header, key));
            writer.Write(data, 0, data.Length);
            writer.Finish();
            return destination.ToArray();
        }

        public static byte[] Decrypt(byte[] data, byte[] key)
        {
            Validate(data, key);
            if (data.Length < SaveEncryptionRecords.HeaderSize ||
                BinaryPrimitives.ReadUInt32LittleEndian(data) != SaveEncryptionRecords.Magic)
                throw new InvalidDataException("Expected encrypted ECSave data.");
            using var source = new MemoryStream(data, writable: false);
            var header = new byte[SaveEncryptionRecords.HeaderSize];
            SaveEncryptionRecords.ReadExactly(source, header, 0, header.Length);
            using var reader = new EncryptedSaveReadStream(source, new SaveEncryptionRecords(header, key), null);
            using var output = new MemoryStream();
            try
            {
                reader.CopyTo(output);
                return output.ToArray();
            }
            finally { Array.Clear(output.GetBuffer(), 0, (int)output.Length); }
        }

        private static void Validate(byte[] data, byte[] key)
        {
            if (data == null) throw new ArgumentNullException(nameof(data));
            if (key == null) throw new ArgumentNullException(nameof(key));
            if (key.Length != 32) throw new ArgumentException("A 32-byte secret key is required.", nameof(key));
        }
    }
}
