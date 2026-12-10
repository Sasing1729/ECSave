using System;
using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;

namespace ECSave
{
    public sealed class EncryptedSaveStorage : ISaveStorage, IDisposable
    {
        private readonly ISaveStorage _storage;
        private readonly byte[] _key;
        private readonly bool _allowLegacyUnencryptedReads;
        private bool _disposed;

        public EncryptedSaveStorage(ISaveStorage storage, byte[] key, bool allowLegacyUnencryptedReads = false)
        {
            _storage = storage ?? throw new ArgumentNullException(nameof(storage));
            if (key == null) throw new ArgumentNullException(nameof(key));
            if (key.Length != 32) throw new ArgumentException("A 32-byte secret key is required.", nameof(key));
            _key = (byte[])key.Clone();
            _allowLegacyUnencryptedReads = allowLegacyUnencryptedReads;
        }

        public Stream OpenWrite()
        {
            byte[] header = SaveEncryptionRecords.CreateHeader();
            var records = CreateRecords(header);
            Stream destination = null;
            try
            {
                destination = _storage.OpenWrite() ?? throw new IOException("Storage returned no write stream.");
                destination.Write(header, 0, header.Length);
                return new EncryptedSaveWriteStream(this, destination, records);
            }
            catch
            {
                records.Dispose();
                if (destination != null)
                {
                    AbortAfterFailure(destination);
                    try { destination.Dispose(); }
                    catch { }
                }
                throw;
            }
        }

        public void CommitWrite(Stream stream)
        {
            var writer = GetWriter(stream);
            Stream destination = writer.StartCompletion();
            try { writer.Finish(); }
            catch
            {
                AbortAfterFailure(destination);
                throw;
            }
            _storage.CommitWrite(destination);
        }

        public void AbortWrite(Stream stream) => _storage.AbortWrite(GetWriter(stream).StartCompletion());

        public Stream OpenRead()
        {
            Stream source = _storage.OpenRead() ?? throw new IOException("Storage returned no read stream.");
            SaveEncryptionRecords records = null;
            try
            {
                byte[] prefix = new byte[4];
                SaveEncryptionRecords.ReadExactly(source, prefix, 0, prefix.Length);
                uint magic = BinaryPrimitives.ReadUInt32LittleEndian(prefix);
                if (magic == SaveEncryptionRecords.Magic)
                {
                    byte[] header = new byte[SaveEncryptionRecords.HeaderSize];
                    prefix.CopyTo(header, 0);
                    SaveEncryptionRecords.ReadExactly(source, header, prefix.Length, header.Length - prefix.Length);
                    records = CreateRecords(header);
                    return new EncryptedSaveReadStream(source, records, null);
                }

                if (_allowLegacyUnencryptedReads &&
                    (magic == SaveFormatConstants.MagicSaveData || magic == SaveFormatConstants.MagicCompressed))
                {
                    lock (_key) ThrowIfDisposed();
                    return new EncryptedSaveReadStream(source, null, prefix);
                }

                throw new InvalidDataException("Expected an encrypted ECSave file.");
            }
            catch
            {
                records?.Dispose();
                try { source.Dispose(); }
                catch { }
                throw;
            }
        }

        public void Dispose()
        {
            lock (_key)
            {
                _disposed = true;
                CryptographicOperations.ZeroMemory(_key);
            }
        }

        private SaveEncryptionRecords CreateRecords(byte[] header)
        {
            lock (_key)
            {
                ThrowIfDisposed();
                return new SaveEncryptionRecords(header, _key);
            }
        }

        private void ThrowIfDisposed()
        {
            if (_disposed) throw new ObjectDisposedException(nameof(EncryptedSaveStorage));
        }

        private EncryptedSaveWriteStream GetWriter(Stream stream)
        {
            if (stream is EncryptedSaveWriteStream writer && ReferenceEquals(writer.Owner, this)) return writer;
            throw new ArgumentException("This stream belongs to another storage or is not a write stream.", nameof(stream));
        }

        private void AbortAfterFailure(Stream destination)
        {
            try { _storage.AbortWrite(destination); }
            catch { }
        }
    }
}
