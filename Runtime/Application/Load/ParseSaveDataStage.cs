using System;
using ECSave.Application.Execution;
using ECSave.Application.Pipeline;
using ECSave.Codec.Format;
using ECSave.Dod.Validation;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;

namespace ECSave.Application.Load
{
    /// <summary>The uncompressed bytes owned by this Load operation.</summary>
    internal readonly struct RawSaveBytes
    {
        internal readonly NativeArray<byte> Bytes;

        internal RawSaveBytes(NativeArray<byte> bytes) => Bytes = bytes;
    }

    internal sealed class ParseSaveDataStage : IStage<RawSaveBytes, SaveDataView>
    {
        internal static SaveDataView ParseImmediately(in RawSaveBytes input, BufferScope buffers)
        {
            using var scratch = new BufferScope();
            var validation = Prepare(input.Bytes, buffers, scratch);
            validation.Execute();
            return GetResult(in validation);
        }

        public IStageRun<SaveDataView> Start(in RawSaveBytes input, StageServices services) =>
            new Run(input.Bytes, services.Buffers);

        private sealed class Run : IStageRun<SaveDataView>
        {
            private readonly NativeArray<byte> _bytes;
            private readonly BufferScope _buffers;
            private BufferScope _scratch;
            private ValidateSaveDataJob _validation;
            private bool _scheduled;

            internal Run(NativeArray<byte> bytes, BufferScope buffers)
            {
                _bytes = bytes;
                _buffers = buffers;
            }

            public JobHandle PendingJobs { get; private set; }
            public Action PendingWork => _scratch == null ? null : _scratch.Dispose;
            public SaveDataView Output { get; private set; }

            public StageWait Poll()
            {
                if (_scheduled)
                {
                    if (_scratch.IsDisposed) return StageWait.None;
                    Output = GetResult(in _validation);
                    return StageWait.Offload;
                }

                _scratch = _buffers.Own(new BufferScope());
                _validation = Prepare(_bytes, _buffers, _scratch);
                PendingJobs = _validation.Schedule();
                _scheduled = true;
                return StageWait.Jobs;
            }
        }

        private static SaveDataView GetResult(in ValidateSaveDataJob validation)
        {
            if (!validation.TryGetCompletedView(out var result, out var error))
                throw new PipelineFailureException(error);
            return result;
        }

        private static unsafe ValidateSaveDataJob Prepare(NativeArray<byte> source, BufferScope buffers, BufferScope scratch)
        {
            if (!source.IsCreated) throw new PipelineFailureException(StoredErrorCode.BoundsExceeded);
            var bytes = (byte*)NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(source);
            if (!SaveDataValidator.ReadHeader(bytes, source.Length, out var header, out var error, requireSupportedFormat: true))
                throw new PipelineFailureException(error);
            if (header.SectionCount > (source.Length - header.SectionsOffset) / SaveFormatConstants.SectionFrameSize)
                throw new PipelineFailureException(StoredErrorCode.BoundsExceeded);

            var sections = buffers.AllocateArray<SectionEntry>(header.SectionCount, NativeArrayOptions.UninitializedMemory);
            if (!SaveDataValidator.ReadSections(bytes, source.Length, in header, sections, out var bounds, out error))
                throw new PipelineFailureException(error);

            int bitBytes = (bounds.EntityCount + 7) / 8;
            return new ValidateSaveDataJob
            {
                Bytes = source,
                Sections = sections,
                Header = header,
                Bounds = bounds,
                Scratch = new ValidationScratch
                {
                    PiKeys = scratch.AllocateArray<StoredPersistentId>(bounds.PiCount, NativeArrayOptions.UninitializedMemory),
                    EntityBits = scratch.AllocateArray<byte>(bitBytes, NativeArrayOptions.UninitializedMemory),
                    MembershipBits = scratch.AllocateArray<byte>(bitBytes, NativeArrayOptions.UninitializedMemory),
                    ChecksumBytes = scratch.AllocateArray<byte>(Math.Min(source.Length, Checksum.BlockSize), NativeArrayOptions.UninitializedMemory),
                },
                Error = scratch.AllocateArray<StoredErrorCode>(1, NativeArrayOptions.UninitializedMemory),
            };
        }
    }
}
