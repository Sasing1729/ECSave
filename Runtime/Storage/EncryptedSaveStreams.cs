using System;
using System.IO;
using System.Security.Cryptography;

namespace ECSave
{
    internal abstract class EncryptedSaveStream : Stream
    {
        protected readonly Stream Inner;
        protected readonly SaveEncryptionRecords Records;
        protected readonly byte[] Buffer;
        protected bool IsDisposed { get; private set; }

        protected EncryptedSaveStream(Stream inner, SaveEncryptionRecords records)
        {
            Inner = inner;
            Records = records;
            Buffer = records == null ? Array.Empty<byte>() : new byte[SaveEncryptionRecords.BlockSize];
        }

        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        protected void ThrowIfDisposed()
        {
            if (IsDisposed) throw new ObjectDisposedException(GetType().Name);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && !IsDisposed)
            {
                IsDisposed = true;
                CryptographicOperations.ZeroMemory(Buffer);
                Records?.Dispose();
                Inner.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    internal sealed class EncryptedSaveWriteStream : EncryptedSaveStream
    {
        internal readonly EncryptedSaveStorage Owner;
        private int _count;
        private bool _completionStarted;
        private bool _failed;

        internal EncryptedSaveWriteStream(EncryptedSaveStorage owner, Stream inner, SaveEncryptionRecords records)
            : base(inner, records) => Owner = owner;

        public override bool CanRead => false;
        public override bool CanWrite => !IsDisposed && !_completionStarted && !_failed;
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (buffer == null) throw new ArgumentNullException(nameof(buffer));
            Write(buffer.AsSpan(offset, count));
        }

        public override void Write(ReadOnlySpan<byte> source)
        {
            RequireWritable();
            while (!source.IsEmpty)
            {
                int copied = Math.Min(Buffer.Length - _count, source.Length);
                source.Slice(0, copied).CopyTo(Buffer.AsSpan(_count));
                _count += copied;
                source = source.Slice(copied);
                if (_count == Buffer.Length) WriteRecord(_count);
            }
        }

        public override void Flush()
        {
            RequireWritable();
            FlushPending();
        }

        internal Stream StartCompletion()
        {
            ThrowIfDisposed();
            if (_completionStarted) throw new InvalidOperationException("The write is already complete.");
            _completionStarted = true;
            return Inner;
        }

        internal void Finish()
        {
            if (_failed) throw new IOException("An encrypted write has already failed.");
            if (_count != 0) WriteRecord(_count);
            WriteRecord(0);
            Inner.Flush();
        }

        private void FlushPending()
        {
            if (_count != 0) WriteRecord(_count);
            _failed = true;
            Inner.Flush();
            _failed = false;
        }

        private void WriteRecord(int count)
        {
            _failed = true;
            Records.Write(Inner, Buffer, count);
            _count = 0;
            _failed = false;
        }

        private void RequireWritable()
        {
            ThrowIfDisposed();
            if (!CanWrite) throw new IOException("The encrypted write cannot continue.");
        }
    }

    internal sealed class EncryptedSaveReadStream : EncryptedSaveStream
    {
        private readonly byte[] _legacyPrefix;
        private int _offset;
        private int _count;
        private bool _finished;
        private bool _failed;

        internal EncryptedSaveReadStream(Stream inner, SaveEncryptionRecords records, byte[] legacyPrefix)
            : base(inner, records)
        {
            _legacyPrefix = legacyPrefix;
            _count = legacyPrefix?.Length ?? 0;
        }

        public override bool CanRead => !IsDisposed && !_failed;
        public override bool CanWrite => false;
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => ThrowIfDisposed();

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (buffer == null) throw new ArgumentNullException(nameof(buffer));
            return Read(buffer.AsSpan(offset, count));
        }

        public override int Read(Span<byte> destination)
        {
            ThrowIfDisposed();
            if (_failed) throw new IOException("The encrypted read cannot continue.");
            if (destination.IsEmpty || _finished) return 0;
            if (_offset == _count)
            {
                if (_legacyPrefix != null) return Inner.Read(destination);
                _failed = true;
                _count = Records.Read(Inner, Buffer);
                _failed = false;
                _offset = 0;
                if (_count == 0)
                {
                    _finished = true;
                    return 0;
                }
            }

            byte[] source = _legacyPrefix ?? Buffer;
            int copied = Math.Min(_count - _offset, destination.Length);
            source.AsSpan(_offset, copied).CopyTo(destination);
            _offset += copied;
            return copied;
        }
    }
}
