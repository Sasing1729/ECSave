using System;
using ECSave.Application.Pipeline;
using ECSave.Codec.Format;
using ECSave.Dod.Validation;
using Unity.Jobs;
using Unity.Profiling;

namespace ECSave.Application.Load
{
    internal sealed class ReadAndParseSaveDataStage : IStage<LoadReadRequest, SaveDataView>
    {
        internal static readonly ProfilerMarker ReadWork = new ProfilerMarker("ECSave.Load.ReadInput");
        internal static readonly ProfilerMarker MappingWork = new ProfilerMarker("ECSave.Load.PrepareMapping");
        private readonly LoadMappingPreparation _mapping;

        internal ReadAndParseSaveDataStage(LoadMappingPreparation mapping = null) => _mapping = mapping;

        public IStageRun<SaveDataView> Start(in LoadReadRequest input, StageServices services) =>
            new Run(in input, services, _mapping);

        private sealed class Run : IStageRun<SaveDataView>
        {
            private readonly LoadReadRequest _request;
            private readonly StageServices _services;
            private readonly int _startThread = Environment.CurrentManagedThreadId;
            private ParseSaveDataStage.Run _parse;
            private readonly LoadMappingPreparation _mapping;

            internal Run(in LoadReadRequest request, StageServices services, LoadMappingPreparation mapping)
            {
                _request = request;
                _services = services;
                _mapping = mapping;
            }

            public JobHandle PendingJobs { get; private set; }
            public Action PendingWork => _parse == null ? ReadAndPrepare : _parse.PendingWork;
            public SaveDataView Output => _parse.Output;

            public StageWait Poll()
            {
                if (_parse == null)
                {
                    using var timing = ReadSaveDataStage.MainThreadWork.Auto();
                    return StageWait.Offload;
                }
                var wait = _parse.Poll();
                if (wait == StageWait.None && _parse.Output.Header.FormatVersion == SaveFormatConstants.FullRestoreFormatVersion)
                {
                    if (_services.RestrictedRestoreRegion)
                        throw new PipelineFailureException(StoredErrorCode.FeatureMismatch,
                            "This save omits deletion records. Use RestoreRegion.All(DeletePolicy.FullRestore) to restore it.");
                    _services.RequiresFullRestore = true;
                }
                if (wait != StageWait.Jobs) return wait;
                PendingJobs = _mapping?.Schedule(_parse.PendingJobs, _parse.EntityTableJobs) ?? _parse.PendingJobs;
                if (!PendingJobs.IsCompleted) JobHandle.ScheduleBatchedJobs();
                return wait;
            }

            private void ReadAndPrepare()
            {
                RawSaveBytes bytes;
                using (ReadWork.Auto())
                    bytes = ReadSaveDataStage.ReadImmediately(in _request, _services.Buffers, _services.Gate);
                _services.Gate.ThrowIfCancellationRequested();
                _parse = new ParseSaveDataStage.Run(bytes.Bytes, _services.Buffers);
                using (MappingWork.Auto()) _mapping?.Prepare(_parse.PendingTable, _services.Buffers);
                if (_mapping != null && !_mapping.NeedsRegionJob && _startThread != Environment.CurrentManagedThreadId &&
                    bytes.Bytes.Length <= Checksum.BlockSize &&
                    _parse.PendingTable.Rows.Length <= LoadMappingValidation.AutomaticMapping.MaximumRowsPerBatch)
                {
                    _services.Gate.ThrowIfCancellationRequested();
                    _parse.ValidateOnWorker();
                }
            }
        }
    }
}
