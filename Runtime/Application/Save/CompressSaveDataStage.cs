using System;
using ECSave.Application.Execution;
using ECSave.Application.Pipeline;
using ECSave.Codec.Format;
using ECSave.Dod.Jobs;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;

namespace ECSave.Application.Save
{
    internal readonly struct PreparedSaveBytes
    {
        internal readonly NativeArray<byte> Bytes;
        internal readonly bool IsCompressed;
        internal readonly ushort FormatVersion;

        internal PreparedSaveBytes(NativeArray<byte> bytes, bool isCompressed, ushort formatVersion = 0)
        {
            Bytes = bytes;
            IsCompressed = isCompressed;
            FormatVersion = formatVersion;
        }
    }

    internal sealed class CompressSaveDataStage : IStage<NativeArray<byte>, PreparedSaveBytes>
    {
        private readonly bool _enabled;

        internal CompressSaveDataStage(bool enabled) => _enabled = enabled;

        public IStageRun<PreparedSaveBytes> Start(in NativeArray<byte> input, StageServices services) =>
            new Run(input, _enabled, services.Buffers);

        private sealed class Run : IStageRun<PreparedSaveBytes>
        {
            private readonly NativeArray<byte> _input;
            private readonly bool _enabled;
            private readonly BufferScope _buffers;
            private readonly ushort _formatVersion;
            private BufferScope _compressionBuffers;
            private NativeArray<byte> _output;
            private NativeArray<int> _written;
            private NativeArray<CompressionError> _error;

            internal unsafe Run(NativeArray<byte> input, bool enabled, BufferScope buffers)
            {
                _input = input;
                _enabled = enabled;
                _buffers = buffers;
                if (input.IsCreated && input.Length >= SaveDataFrameFormat.VersionPrefixSize)
                    _formatVersion = SaveDataFrameFormat.FormatVersion((byte*)input.GetUnsafeReadOnlyPtr());
            }

            public JobHandle PendingJobs { get; private set; }
            public Action PendingWork => null;
            public PreparedSaveBytes Output { get; private set; }

            public StageWait Poll()
            {
                if (Output.Bytes.IsCreated) return StageWait.None;
                if (!_enabled)
                {
                    Output = new PreparedSaveBytes(_input, false, _formatVersion);
                    return StageWait.None;
                }
                if (_compressionBuffers == null)
                {
                    if (!_input.IsCreated || _input.Length < Compression.MinUncompressedSize ||
                        _input.Length > Compression.MaxUncompressedSize)
                        throw new PipelineFailureException(StoredErrorCode.BoundsExceeded);
                    _compressionBuffers = _buffers.Own(new BufferScope());
                    _output = _compressionBuffers.AllocateArray<byte>((int)Compression.MaxCompressedSize(_input.Length),
                        NativeArrayOptions.UninitializedMemory);
                    _written = _compressionBuffers.AllocateArray<int>(1, NativeArrayOptions.UninitializedMemory);
                    _error = _compressionBuffers.AllocateArray<CompressionError>(1, NativeArrayOptions.UninitializedMemory);
                    PendingJobs = new CompressSaveDataJob { Input = _input, Output = _output, Written = _written, Error = _error }.Schedule();
                    return StageWait.Jobs;
                }

                if (_error[0] != CompressionError.None)
                    throw new PipelineFailureException(Compression.ToErrorCode(_error[0]));
                if (Compression.IsEffective(_written[0], _input.Length))
                    Output = new PreparedSaveBytes(_output.GetSubArray(0, _written[0]), true, _formatVersion);
                else
                {
                    _compressionBuffers.Dispose();
                    Output = new PreparedSaveBytes(_input, false, _formatVersion);
                }
                return StageWait.None;
            }
        }
    }
}
