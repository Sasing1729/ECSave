using System;
using System.Collections.Generic;
using ECSave.Application.Diagnostics;
using ECSave.Application.Pipeline;
using ECSave.Application.Tracking;
using ECSave.EcsGateway.Managed;
using ECSave.Model;
using ECSave.Registration;
using Unity.Entities;
using Unity.Jobs;
using Unity.Profiling;

namespace ECSave.Application.Save
{
    internal sealed class SaveOperation : IStage<TrackingCoordinator, SaveResult>
    {
        internal static readonly ProfilerMarker FinalizationWork = new ProfilerMarker("ECSave.Save.S9.Result");
        internal static readonly ProfilerMarker EncodePreparationWork = new ProfilerMarker("ECSave.Save.S6S7.Preparation");
        private readonly ushort _gameDataVersion;
        private readonly IReadOnlyList<EntityMatch> _selections;
        private readonly IReadOnlyList<IKernelScheduler> _schedulers;
        private readonly IReadOnlyCollection<Type> _ignoredUnregisteredTypes;
        private readonly SaveRuntimeSettings _settings;
        private readonly IStage<IndexedSaveSnapshot, PreparedSaveBytes> _encode;
        private readonly WriteSaveDataStage _write;

        internal SaveOperation(ushort gameDataVersion, byte[] worldIdentity, IReadOnlyList<EntityMatch> selections,
            IReadOnlyList<IKernelScheduler> schedulers, bool compressionEnabled, ISaveStorage storage,
            IReadOnlyCollection<Type> ignoredUnregisteredTypes = null, SaveRuntimeSettings? settings = null)
        {
            _gameDataVersion = gameDataVersion;
            _selections = selections;
            _schedulers = schedulers;
            _ignoredUnregisteredTypes = ignoredUnregisteredTypes;
            _settings = settings ?? SaveRuntimeSettings.Default;
            _encode = SaveDataPipeline.Encode(gameDataVersion, worldIdentity, schedulers, compressionEnabled);
            _write = new WriteSaveDataStage(storage);
        }

        internal SaveResult RunSynchronously(TrackingCoordinator tracking, StageServices services)
        {
            try { return SyncDriver.Drive(this, tracking, services); }
            catch (Exception failure) { return ResolveFailure(failure, services); }
        }

        internal SaveResult ResolveFailure(Exception failure, StageServices services)
        {
            if (failure is OperationCanceledException && services.Gate.IsCancellationRequested)
            {
                return CollectResult(services, ResultKind.Canceled);
            }
            if (failure is SaveStorageWriteException storageFailure)
            {
                return CollectFailure(services, FailureKind.StorageFailed, DiagnosticCode.Other,
                    Describe(storageFailure.InnerException), "S8");
            }
            if (failure is PipelineFailureException pipelineFailure)
            {
                ErrorCodeMapper.Map(pipelineFailure.ErrorCode, applying: false, out var kind, out var diagnostic);
                if (kind == FailureKind.CorruptedData) kind = FailureKind.ValidationFailed;
                return CollectFailure(services, kind, diagnostic, pipelineFailure.Message, "Save");
            }
            return CollectFailure(services, FailureKind.ValidationFailed, DiagnosticCode.Other, Describe(failure), "Save");
        }

        private static string Describe(Exception error) => $"{error.GetType().Name}: {error.Message}";

        public IStageRun<SaveResult> Start(in TrackingCoordinator input, StageServices services)
        {
            services.Gate.ThrowIfCancellationRequested();
            return Pipeline.Pipeline.Begin(new SynchronizeSaveTrackingStage(_ignoredUnregisteredTypes, _settings))
                .Then(new CaptureSaveSnapshotStage(input.World, _selections, _schedulers))
                .Then(new BuildSaveEntityTableStage())
                .Then(new CommitSnapshot(this, input)).Start(in input, services);
        }

        private static SaveResult CollectFailure(StageServices services, FailureKind failure,
            DiagnosticCode code, string message, string stage)
        {
            if (code != DiagnosticCode.MissingNotificationPersistentId)
                services.Diagnostics.AddDiagnostic(new DiagnosticItem(code, message, null, DiagnosticTarget.ForSection(stage)));
            return CollectResult(services, ResultKind.Failure, failure);
        }

        private static SaveResult CollectResult(StageServices services, ResultKind kind,
            FailureKind? failure = null, SaveDataInfo? info = null)
        {
            var warnings = services.GetWarnings();
            if (kind == ResultKind.Success && warnings.Length != 0) kind = ResultKind.SuccessWithWarnings;
            return new SaveResult(kind, failure, warnings, services.GetDiagnostics(), info);
        }

        private sealed class CommitSnapshot : IStage<IndexedSaveSnapshot, SaveResult>
        {
            private readonly SaveOperation _operation;
            private readonly TrackingCoordinator _tracking;

            internal CommitSnapshot(SaveOperation operation, TrackingCoordinator tracking)
            {
                _operation = operation;
                _tracking = tracking;
            }

            public IStageRun<SaveResult> Start(in IndexedSaveSnapshot input, StageServices services) =>
                new Run(_operation, _tracking, input, services);
        }

        private sealed class Run : IStageRun<SaveResult>
        {
            private readonly SaveOperation _operation;
            private readonly TrackingCoordinator _tracking;
            private readonly IndexedSaveSnapshot _snapshot;
            private readonly StageServices _services;
            private IStageRun<PreparedSaveBytes> _active;
            private bool _writing;
            private bool _finished;

            internal Run(SaveOperation operation, TrackingCoordinator tracking, IndexedSaveSnapshot snapshot, StageServices services)
            {
                _operation = operation;
                _tracking = tracking;
                _snapshot = snapshot;
                _services = services;
                using (EncodePreparationWork.Auto()) _active = operation._encode.Start(in snapshot, services);
            }

            public JobHandle PendingJobs => _active.PendingJobs;
            public Action PendingWork => _active.PendingWork;
            public SaveResult Output { get; private set; }

            public StageWait Poll()
            {
                if (_finished) return StageWait.None;

                StageWait wait;
                if (_writing) wait = _active.Poll();
                else
                {
                    using (EncodePreparationWork.Auto()) wait = _active.Poll();
                }
                if (wait != StageWait.None) return wait;
                var bytes = _active.Output;
                if (!_writing)
                {
                    CheckSnapshotOrder();
                    _active = _operation._write.Start(in bytes, _services);
                    _writing = true;
                    return _active.Poll();
                }

                using var timing = FinalizationWork.Auto();
                _tracking.PiState.CollectAfterSuccessfulSave(_snapshot.AutoTombstones);
                var info = new SaveDataInfo(bytes.FormatVersion, _operation._gameDataVersion,
                    _snapshot.Table.Exists.Length, _snapshot.LivePiCount, _snapshot.Table.PiCount - _snapshot.LivePiCount,
                    bytes.Bytes.Length, bytes.IsCompressed);
                Output = CollectResult(_services, ResultKind.Success, info: info);
                _finished = true;
                return StageWait.None;
            }

            private void CheckSnapshotOrder()
            {
                var world = _tracking.World;
                if (EcsWorld.IsCreated(world) &&
                    EcsStructural.GetEntityOrderVersion(EcsWorld.GetEntityManager(world)) != _snapshot.EntityOrderVersion)
                    _services.Diagnostics.AddWarning(new WarningItem(WarningCode.OrderViolationInfo, WarningSeverity.Info,
                        "The World changed structurally after the Save snapshot was captured.", "World",
                        "The saved data represents the snapshot taken before this change."));
            }
        }
    }
}
