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
        internal readonly Func<Stream> OpenRead;
        internal readonly bool CompressionEnabled;

        internal LoadReadRequest(Func<Stream> openRead, bool compressionEnabled)
        {
            OpenRead = openRead ?? throw new ArgumentNullException(nameof(openRead));
            CompressionEnabled = compressionEnabled;
        }
    }

    internal sealed class SaveStorageReadException : IOException
    {
        internal SaveStorageReadException(Exception inner) : base("Could not read SaveData from storage.", inner) { }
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

        public IStageRun<RawSaveBytes> Start(in LoadReadRequest input, StageServices services) =>
            new Run(in input, services.Buffers, services.Gate);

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
                if (_waiting) return StageWait.None;
                _waiting = true;
                return StageWait.Offload;
            }

            private unsafe void Read()
            {
                _gate.ThrowIfCancellationRequested();
                Stream stream;
                try { stream = _request.OpenRead() ?? throw new InvalidOperationException("OpenRead returned no stream."); }
                catch (Exception error) { throw new SaveStorageReadException(error); }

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
                    catch { /* Disposing storage must not replace the Load result. */ }
                }
            }

            private unsafe RawSaveBytes ReadPlain(Stream stream, byte[] prefix, int prefixLength)
            {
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
                    int read;
                    try { read = stream.Read(destination, offset + total, count - total); }
                    catch (Exception error) { throw new SaveStorageReadException(error); }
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
