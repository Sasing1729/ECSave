using System;
using System.Buffers;
using System.IO;
using ECSave.Application.Execution;
using ECSave.Application.Pipeline;
using ECSave.Codec.Format;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;

namespace ECSave.Application.Load
{
    internal readonly struct LoadReadRequest
    {
        private readonly Func<Stream> _openRead;
        private readonly byte[] _data;
        internal readonly bool CompressionEnabled;

        internal LoadReadRequest(byte[] data, bool compressionEnabled)
        {
            _data = data ?? throw new ArgumentNullException(nameof(data));
            _openRead = null;
            CompressionEnabled = compressionEnabled;
        }

        internal byte[] Data => _data;
        internal Stream OpenRead() => _data == null ? _openRead() : new MemoryStream(_data, writable: false);

        internal LoadReadRequest(Func<Stream> openRead, bool compressionEnabled)
        {
            _data = null;
            _openRead = openRead ?? throw new ArgumentNullException(nameof(openRead));
            CompressionEnabled = compressionEnabled;
        }
    }

    internal sealed class ReadSaveDataStage : IStage<LoadReadRequest, RawSaveBytes>
    {
        internal static RawSaveBytes ReadImmediately(in LoadReadRequest input, BufferScope buffers, CancellationGate gate,
            Action<ushort> inspectFormatVersion = null)
        {
            var run = new Run(in input, buffers, gate, inspectFormatVersion);
            run.PendingWork();
            return run.Output;
        }

        internal static readonly Unity.Profiling.ProfilerMarker MainThreadWork = new Unity.Profiling.ProfilerMarker("ECSave.Load.ReadSaveData");

        public IStageRun<RawSaveBytes> Start(in LoadReadRequest input, StageServices services)
        {
            return new Run(in input, services.Buffers, services.Gate);
        }

        private sealed class Run : IStageRun<RawSaveBytes>
        {
            private readonly LoadReadRequest _request;
            private readonly BufferScope _buffers;
            private readonly CancellationGate _gate;
            private readonly Action<ushort> _inspectFormatVersion;
            private bool _waiting;

            internal Run(in LoadReadRequest request, BufferScope buffers, CancellationGate gate,
                Action<ushort> inspectFormatVersion = null)
            {
                _request = request;
                _buffers = buffers;
                _gate = gate;
                _inspectFormatVersion = inspectFormatVersion;
                PendingWork = Read;
            }

            public JobHandle PendingJobs => default;
            public Action PendingWork { get; }
            public RawSaveBytes Output { get; private set; }

            public StageWait Poll()
            {
                using var measurement = MainThreadWork.Auto();
                if (_waiting) return StageWait.None;
                _waiting = true;
                return StageWait.Offload;
            }

            private unsafe void Read()
            {
                _gate.ThrowIfCancellationRequested();
                var data = _request.Data;
                if (data != null)
                {
                    Output = ReadByteArray(data);
                    return;
                }

                var stream = _request.OpenRead() ?? throw new InvalidOperationException("Missing input stream.");
                try
                {
                    var prefix = new byte[Compression.HeaderSize];
                    ReadExactly(stream, prefix, 0, sizeof(uint));
                    fixed (byte* bytes = prefix)
                    {
                        uint magic = CanonicalFormat.ReadU32(bytes);
                        if (magic == SaveFormatConstants.MagicSaveData)
                        {
                            int prefixLength = sizeof(uint);
                            if (_inspectFormatVersion != null)
                            {
                                prefixLength = SaveDataFrameFormat.VersionPrefixSize;
                                ReadExactly(stream, prefix, sizeof(uint), prefixLength - sizeof(uint));
                                _inspectFormatVersion(SaveDataFrameFormat.FormatVersion(bytes));
                            }
                            Output = ReadPlain(stream, prefix, prefixLength);
                        }
                        else if (magic == SaveFormatConstants.MagicCompressed)
                        {
                            if (!_request.CompressionEnabled) throw new PipelineFailureException(StoredErrorCode.FeatureMismatch);
                            ReadExactly(stream, prefix, sizeof(uint), prefix.Length - sizeof(uint));
                            RequireValid(Compression.TryParseHeader(bytes, out var header));
                            Output = ReadCompressed(stream, in header);
                        }
                        else throw new PipelineFailureException(StoredErrorCode.BadMagic);
                    }
                }
                finally
                {
                    try { stream.Dispose(); }
                    catch { /* Disposing input must not replace the Load result. */ }
                }
            }

            private unsafe RawSaveBytes ReadByteArray(byte[] source)
            {
                if (source.Length < sizeof(uint)) throw new PipelineFailureException(StoredErrorCode.BoundsExceeded);

                fixed (byte* bytes = source)
                {
                    uint magic = CanonicalFormat.ReadU32(bytes);
                    if (magic == SaveFormatConstants.MagicSaveData)
                    {
                        if (_inspectFormatVersion != null)
                        {
                            if (source.Length < SaveDataFrameFormat.VersionPrefixSize)
                                throw new PipelineFailureException(StoredErrorCode.BoundsExceeded);
                            _inspectFormatVersion(SaveDataFrameFormat.FormatVersion(bytes));
                        }
                        if (source.Length > SaveFormatConstants.MaxUncompressedSize)
                            throw new PipelineFailureException(StoredErrorCode.LimitExceeded);
                        _gate.ThrowIfCancellationRequested();
                        var output = _buffers.AllocateArray<byte>(source.Length, NativeArrayOptions.UninitializedMemory);
                        UnsafeUtility.MemCpy(output.GetUnsafePtr(), bytes, source.Length);
                        return new RawSaveBytes(output);
                    }

                    if (magic == SaveFormatConstants.MagicCompressed)
                    {
                        if (!_request.CompressionEnabled) throw new PipelineFailureException(StoredErrorCode.FeatureMismatch);
                        if (source.Length < Compression.HeaderSize)
                            throw new PipelineFailureException(StoredErrorCode.BoundsExceeded);
                        RequireValid(Compression.TryParseHeader(bytes, out var header));
                        return ReadCompressedMemory(new ArraySegment<byte>(source), Compression.HeaderSize, in header);
                    }
                }

                throw new PipelineFailureException(StoredErrorCode.BadMagic);
            }

            private unsafe RawSaveBytes ReadMemoryStream(MemoryStream stream, byte[] prefix, int prefixLength)
            {
                _gate.ThrowIfCancellationRequested();
                long length = stream.Length - stream.Position + prefixLength;
                if (length > SaveFormatConstants.MaxUncompressedSize)
                    throw new PipelineFailureException(StoredErrorCode.LimitExceeded);
                var output = _buffers.AllocateArray<byte>((int)length, NativeArrayOptions.UninitializedMemory);
                var bytes = (byte*)output.GetUnsafePtr();
                fixed (byte* source = prefix) UnsafeUtility.MemCpy(bytes, source, prefixLength);
                for (int offset = prefixLength; offset < output.Length;)
                {
                    _gate.ThrowIfCancellationRequested();
                    int size = Math.Min(Compression.BlockSize, output.Length - offset);
                    int read = stream.Read(new Span<byte>(bytes + offset, size));
                    if (read == 0) throw new PipelineFailureException(StoredErrorCode.BoundsExceeded);
                    offset += read;
                }
                return new RawSaveBytes(output);
            }

            private unsafe RawSaveBytes ReadPlain(Stream stream, byte[] prefix, int prefixLength)
            {
                if (stream.GetType() == typeof(MemoryStream))
                    return ReadMemoryStream((MemoryStream)stream, prefix, prefixLength);

                var output = _buffers.AllocateList<byte>();
                var block = ArrayPool<byte>.Shared.Rent(Compression.BlockSize);
                try
                {
                    Buffer.BlockCopy(prefix, 0, block, 0, prefixLength);
                    int copiedPrefix = prefixLength;
                    int count;
                    do
                    {
                        long remaining = SaveFormatConstants.MaxUncompressedSize - output.Length;
                        int capacity = (int)Math.Min(Compression.BlockSize, remaining + 1);
                        count = copiedPrefix + ReadUpTo(stream, block, copiedPrefix, capacity - copiedPrefix);
                        if (count > remaining) throw new PipelineFailureException(StoredErrorCode.LimitExceeded);
                        int start = output.Length;
                        output.ResizeUninitialized(start + count);
                        fixed (byte* bytes = block)
                            UnsafeUtility.MemCpy(output.GetUnsafePtr() + start, bytes, count);
                        copiedPrefix = 0;
                    } while (count == Compression.BlockSize);
                    return new RawSaveBytes(output.AsArray());
                }
                finally { ArrayPool<byte>.Shared.Return(block); }
            }

            private unsafe RawSaveBytes ReadCompressed(Stream stream, in CompressedHeader header)
            {
                if (stream is MemoryStream memoryStream && memoryStream.TryGetBuffer(out ArraySegment<byte> segment))
                    return ReadCompressedMemory(segment, memoryStream.Position, in header);

                var frame = new byte[Compression.BlockHeaderSize];
                var blocks = new StoredBlock[header.BlockCount];
                byte* versionPrefix = stackalloc byte[SaveDataFrameFormat.VersionPrefixSize];
                long compressedTotal = Compression.HeaderSize;
                int verifiedLength = 0;
                for (int index = 0; index < blocks.Length; index++)
                {
                    ReadExactly(stream, frame, 0, frame.Length);
                    byte mode = frame[0];
                    uint stored;
                    fixed (byte* bytes = frame) stored = CanonicalFormat.ReadU32(bytes + 1);
                    RequireValid(Compression.CheckBlock(in header, index, mode, stored));
                    var block = new byte[(int)stored];
                    ReadExactly(stream, block, 0, block.Length);

                    int length = Compression.BlockLength(header.UncompressedSize, index);
                    int prefixLength = index == 0 && _inspectFormatVersion != null && length >= SaveDataFrameFormat.VersionPrefixSize
                        ? SaveDataFrameFormat.VersionPrefixSize : 0;
                    fixed (byte* bytes = block)
                        RequireValid(Compression.ValidateBlockAndReadPrefix(mode, bytes, block.Length, length, versionPrefix, prefixLength));
                    if (prefixLength != 0 && CanonicalFormat.ReadU32(versionPrefix) == SaveFormatConstants.MagicSaveData)
                        _inspectFormatVersion(SaveDataFrameFormat.FormatVersion(versionPrefix));

                    blocks[index] = new StoredBlock(mode, block);
                    verifiedLength += length;
                    compressedTotal += frame.Length + stored;
                }
                if (ReadUpTo(stream, frame, 0, 1) != 0) throw new PipelineFailureException(StoredErrorCode.BoundsExceeded);
                RequireValid(Compression.CheckTotals(in header, compressedTotal));
                _gate.ThrowIfCancellationRequested();

                var output = _buffers.AllocateArray<byte>(verifiedLength, NativeArrayOptions.UninitializedMemory);
                byte* destination = (byte*)output.GetUnsafePtr();
                for (int index = 0; index < blocks.Length; index++)
                {
                    _gate.ThrowIfCancellationRequested();
                    var block = blocks[index];
                    int length = Compression.BlockLength(header.UncompressedSize, index);
                    fixed (byte* source = block.Bytes)
                        RequireValid(Compression.DecompressBlock(block.Mode, source, block.Bytes.Length, destination, length));
                    destination += length;
                    blocks[index] = default;
                }
                return new RawSaveBytes(output);
            }

            private unsafe RawSaveBytes ReadCompressedMemory(ArraySegment<byte> segment, long position,
                in CompressedHeader header)
            {
                if (position < 0 || position > segment.Count)
                    throw new PipelineFailureException(StoredErrorCode.BoundsExceeded);

                int cursor = segment.Offset + (int)position;
                int dataStart = cursor;
                int end = segment.Offset + segment.Count;
                int blockCount = (int)header.BlockCount;
                int verifiedLength = 0;
                long compressedTotal = Compression.HeaderSize;
                byte* versionPrefix = stackalloc byte[SaveDataFrameFormat.VersionPrefixSize];

                fixed (byte* source = segment.Array)
                {
                    for (int index = 0; index < blockCount; index++)
                    {
                        _gate.ThrowIfCancellationRequested();
                        if (end - cursor < Compression.BlockHeaderSize)
                            throw new PipelineFailureException(StoredErrorCode.BoundsExceeded);

                        byte mode = source[cursor];
                        uint stored = CanonicalFormat.ReadU32(source + cursor + 1);
                        RequireValid(Compression.CheckBlock(in header, index, mode, stored));
                        cursor += Compression.BlockHeaderSize;
                        if (stored > end - cursor)
                            throw new PipelineFailureException(StoredErrorCode.BoundsExceeded);

                        int length = Compression.BlockLength(header.UncompressedSize, index);
                        int prefixLength = index == 0 && _inspectFormatVersion != null &&
                            length >= SaveDataFrameFormat.VersionPrefixSize
                            ? SaveDataFrameFormat.VersionPrefixSize : 0;
                        RequireValid(Compression.ValidateBlockAndReadPrefix(mode, source + cursor, (int)stored,
                            length, versionPrefix, prefixLength));
                        if (prefixLength != 0 && CanonicalFormat.ReadU32(versionPrefix) == SaveFormatConstants.MagicSaveData)
                            _inspectFormatVersion(SaveDataFrameFormat.FormatVersion(versionPrefix));

                        cursor += (int)stored;
                        verifiedLength += length;
                        compressedTotal += Compression.BlockHeaderSize + stored;
                    }

                    if (cursor != end) throw new PipelineFailureException(StoredErrorCode.BoundsExceeded);
                    RequireValid(Compression.CheckTotals(in header, compressedTotal));
                    _gate.ThrowIfCancellationRequested();

                    var output = _buffers.AllocateArray<byte>(verifiedLength, NativeArrayOptions.UninitializedMemory);
                    byte* destination = (byte*)output.GetUnsafePtr();
                    cursor = dataStart;
                    for (int index = 0; index < blockCount; index++)
                    {
                        _gate.ThrowIfCancellationRequested();
                        byte mode = source[cursor];
                        int stored = (int)CanonicalFormat.ReadU32(source + cursor + 1);
                        cursor += Compression.BlockHeaderSize;
                        int length = Compression.BlockLength(header.UncompressedSize, index);
                        RequireValid(Compression.DecompressBlock(mode, source + cursor, stored, destination, length));
                        cursor += stored;
                        destination += length;
                    }
                    return new RawSaveBytes(output);
                }
            }

            private readonly struct StoredBlock
            {
                internal readonly byte Mode;
                internal readonly byte[] Bytes;

                internal StoredBlock(byte mode, byte[] bytes)
                {
                    Mode = mode;
                    Bytes = bytes;
                }
            }

            private void ReadExactly(Stream stream, byte[] destination, int offset, int count)
            {
                if (ReadUpTo(stream, destination, offset, count) != count)
                    throw new PipelineFailureException(StoredErrorCode.BoundsExceeded);
            }

            private int ReadUpTo(Stream stream, byte[] destination, int offset, int count)
            {
                int total = 0;
                while (total < count)
                {
                    _gate.ThrowIfCancellationRequested();
                    int read = stream.Read(destination, offset + total, count - total);
                    if (read == 0) break;
                    total += read;
                }
                return total;
            }

            private static void RequireValid(CompressionError error)
            {
                if (error != CompressionError.None)
                    throw new PipelineFailureException(Compression.ToErrorCode(error));
            }
        }
    }
}
