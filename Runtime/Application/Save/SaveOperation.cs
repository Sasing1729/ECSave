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
    internal sealed class SaveOperation : IStage<TrackingCoordinator, SerializeResult>
    {
        internal static readonly ProfilerMarker FinalizationWork = new ProfilerMarker("ECSave.Serialize.Result");
        internal static readonly ProfilerMarker EncodePreparationWork = new ProfilerMarker("ECSave.Save.S6S7.Preparation");
        private readonly ushort _gameDataVersion;
        private readonly IReadOnlyList<EntityMatch> _selections;
        private readonly IReadOnlyList<IKernelScheduler> _schedulers;
        private readonly IReadOnlyCollection<Type> _ignoredUnregisteredTypes;
        private readonly SaveRuntimeSettings _settings;
        private readonly IStage<IndexedSaveSnapshot, PreparedSaveBytes> _encode;
        private readonly bool _reservePiOnWorker;

        internal SaveOperation(ushort gameDataVersion, byte[] worldIdentity, IReadOnlyList<EntityMatch> selections,
            IReadOnlyList<IKernelScheduler> schedulers, bool compressionEnabled,
            IReadOnlyCollection<Type> ignoredUnregisteredTypes = null, SaveRuntimeSettings? settings = null,
            bool reservePiOnWorker = false)
        {
            _gameDataVersion = gameDataVersion;
            _selections = selections;
            _schedulers = schedulers;
            _ignoredUnregisteredTypes = ignoredUnregisteredTypes;
            _settings = settings ?? SaveRuntimeSettings.Default;
            _encode = SaveDataPipeline.Encode(gameDataVersion, worldIdentity, schedulers, compressionEnabled);
            _reservePiOnWorker = reservePiOnWorker;
        }

        internal SerializeResult RunSynchronously(TrackingCoordinator tracking, StageServices services)
        {
            try { return SyncDriver.Drive(this, tracking, services); }
            catch (Exception failure) { return ResolveFailure(failure, services); }
        }

        internal SerializeResult ResolveFailure(Exception failure, StageServices services)
        {
            if (failure is OperationCanceledException && services.Gate.IsCancellationRequested)
            {
                return CollectResult(services, ResultKind.Canceled);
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

        public IStageRun<SerializeResult> Start(in TrackingCoordinator input, StageServices services)
        {
            services.Gate.ThrowIfCancellationRequested();
            var reservation = _reservePiOnWorker ? SavePiReservation.TryCreate(input, services, _settings) : null;
            var pipeline = Pipeline.Pipeline.Begin(new SynchronizeSaveTrackingStage(_ignoredUnregisteredTypes, _settings))
                .Then(new CaptureSaveSnapshotStage(input.World, _selections, _schedulers, reservation))
                .Then(new BuildSaveEntityTableStage())
                .Then(new SerializeSnapshot(this, input));
            return reservation == null ? pipeline.Start(in input, services)
                : new ChainedRun<TrackingCoordinator, TrackingCoordinator, SerializeResult>(reservation, pipeline, services);
        }

        private static SerializeResult CollectFailure(StageServices services, FailureKind failure,
            DiagnosticCode code, string message, string stage)
        {
            if (code != DiagnosticCode.MissingNotificationPersistentId)
                services.Diagnostics.AddDiagnostic(new DiagnosticItem(code, message, null, DiagnosticTarget.ForSection(stage)));
            return CollectResult(services, ResultKind.Failure, failure);
        }

        private static SerializeResult CollectResult(StageServices services, ResultKind kind,
            FailureKind? failure = null, SaveDataInfo? info = null, byte[] data = null)
        {
            var warnings = services.GetWarnings();
            if (kind == ResultKind.Success && warnings.Length != 0) kind = ResultKind.SuccessWithWarnings;
            return new SerializeResult(kind, failure, warnings, services.GetDiagnostics(), info, data);
        }

        private sealed class SerializeSnapshot : IStage<IndexedSaveSnapshot, SerializeResult>
        {
            private readonly SaveOperation _operation;
            private readonly TrackingCoordinator _tracking;

            internal SerializeSnapshot(SaveOperation operation, TrackingCoordinator tracking)
            {
                _operation = operation;
                _tracking = tracking;
            }

            public IStageRun<SerializeResult> Start(in IndexedSaveSnapshot input, StageServices services) =>
                new Run(_operation, _tracking, input, services);
        }

        private sealed class Run : IStageRun<SerializeResult>
        {
            private readonly SaveOperation _operation;
            private readonly TrackingCoordinator _tracking;
            private readonly IndexedSaveSnapshot _snapshot;
            private readonly StageServices _services;
            private IStageRun<PreparedSaveBytes> _active;
            private bool _encodingComplete;
            private byte[] _data;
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
            public Action PendingWork => _encodingComplete ? CopyOutput : _active.PendingWork;

            private void CopyOutput()
            {
                _services.Gate.ThrowIfCancellationRequested();
                _data = _active.Output.Bytes.ToArray();
                if (!_services.Gate.TryClose()) throw new OperationCanceledException(_services.Gate.Token);
            }
            public SerializeResult Output { get; private set; }

            public StageWait Poll()
            {
                if (_finished) return StageWait.None;

                if (!_encodingComplete)
                {
                    StageWait wait;
                    using (EncodePreparationWork.Auto()) wait = _active.Poll();
                    if (wait != StageWait.None) return wait;
                    CheckSnapshotOrder();
                    _encodingComplete = true;
                    return StageWait.Offload;
                }
                if (_data == null) throw new InvalidOperationException("Serialization output is unavailable.");
                using var timing = FinalizationWork.Auto();
                var bytes = _active.Output;
                var info = new SaveDataInfo(bytes.FormatVersion, _operation._gameDataVersion,
                    _snapshot.Table.Exists.Length, _snapshot.LivePiCount, _snapshot.Table.PiCount - _snapshot.LivePiCount,
                    bytes.Bytes.Length, bytes.IsCompressed);
                Output = CollectResult(_services, ResultKind.Success, info: info, data: _data);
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
