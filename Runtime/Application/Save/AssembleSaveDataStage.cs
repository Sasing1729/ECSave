using System;
using ECSave.Application.Execution;
using ECSave.Application.Pipeline;
using ECSave.Codec.Format;
using ECSave.Dod.Jobs;
using Unity.Collections;
using Unity.Jobs;

namespace ECSave.Application.Save
{
    internal readonly struct EncodedSaveSections
    {
        internal readonly ushort GameDataVersion;
        internal readonly NativeArray<byte> WorldIdentity;
        internal readonly NativeArray<SaveSectionRange> Sections;
        internal readonly NativeArray<byte> Payloads;

        internal EncodedSaveSections(ushort gameDataVersion, NativeArray<byte> worldIdentity,
            NativeArray<SaveSectionRange> sections, NativeArray<byte> payloads)
        {
            GameDataVersion = gameDataVersion;
            WorldIdentity = worldIdentity;
            Sections = sections;
            Payloads = payloads;
        }
    }

    internal sealed class AssembleSaveDataStage : IStage<EncodedSaveSections, NativeArray<byte>>
    {
        public IStageRun<NativeArray<byte>> Start(in EncodedSaveSections input, StageServices services) =>
            new Run(input, services.Buffers);

        private sealed class Run : IStageRun<NativeArray<byte>>
        {
            private readonly EncodedSaveSections _input;
            private readonly BufferScope _buffers;
            private NativeArray<StoredErrorCode> _error;

            internal Run(EncodedSaveSections input, BufferScope buffers)
            {
                _input = input;
                _buffers = buffers;
            }

            public JobHandle PendingJobs { get; private set; }
            public Action PendingWork => null;
            public NativeArray<byte> Output { get; private set; }

            public StageWait Poll()
            {
                if (_error.IsCreated)
                {
                    if (_error[0] != default) throw new PipelineFailureException(_error[0]);
                    return StageWait.None;
                }

                int length = GetOutputLength(in _input);
                var output = _buffers.AllocateArray<byte>(length, NativeArrayOptions.UninitializedMemory);
                _error = _buffers.AllocateArray<StoredErrorCode>(1, NativeArrayOptions.UninitializedMemory);
                PendingJobs = new AssembleSaveDataJob
                {
                    GameDataVersion = _input.GameDataVersion,
                    WorldIdentity = _input.WorldIdentity,
                    Sections = _input.Sections,
                    Payloads = _input.Payloads,
                    Output = output,
                    ChecksumScratch = _buffers.AllocateArray<byte>(Math.Min(length, Checksum.BlockSize), NativeArrayOptions.UninitializedMemory),
                    Error = _error,
                }.Schedule();
                Output = output;
                return StageWait.Jobs;
            }
        }

        private static int GetOutputLength(in EncodedSaveSections input)
        {
            if (!input.WorldIdentity.IsCreated || !input.Payloads.IsCreated || input.Sections.Length == 0)
                throw new PipelineFailureException(StoredErrorCode.SectionMalformed);
            if (input.WorldIdentity.Length > SaveFormatConstants.MaxWorldIdentityBytes ||
                input.Sections.Length > SaveFormatConstants.MaxSectionCount)
                throw new PipelineFailureException(StoredErrorCode.LimitExceeded);

            long length = SaveDataFrameFormat.SectionsOffset(input.WorldIdentity.Length);
            foreach (var section in input.Sections)
            {
                if (section.Offset < 0 || section.Length < 0 || section.Offset > input.Payloads.Length - section.Length)
                    throw new PipelineFailureException(StoredErrorCode.BoundsExceeded);
                length += SaveFormatConstants.SectionFrameSize + (long)section.Length;
                if (length > SaveFormatConstants.MaxUncompressedSize)
                    throw new PipelineFailureException(StoredErrorCode.LimitExceeded);
            }
            return (int)length;
        }
    }
}
