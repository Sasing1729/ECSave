using System;
using ECSave.Application.Diagnostics;
using ECSave.Application.Pipeline;
using ECSave.Application.Registry;
using ECSave.Application.Tracking;
using ECSave.EcsGateway.Managed;
using Unity.Entities;
using Unity.Jobs;
using Unity.Profiling;

namespace ECSave.Application.Load
{
    internal static class LoadOperationPipeline
    {
        internal static readonly ProfilerMarker StartWork = new ProfilerMarker("ECSave.Load.L0.Start");
        internal static readonly ProfilerMarker ResultWork = new ProfilerMarker("ECSave.Load.Result");
        internal static readonly ProfilerMarker TrackingWork = new ProfilerMarker("ECSave.Load.L0.Tracking");

        internal static IStage<LoadReadRequest, LoadResult> Create(TrackingCoordinator tracking, CompiledRegistry registry, RestoreRegion region,
            ushort gameDataVersion, byte[] worldIdentityUtf8, LockSchemaLayouts history,
            int warnAt, int limit, Func<StoredPersistentId, Entity> provider = null,
            Func<StageServices, EntityManager, ILoadDeltaPlanner> delta = null, string migrationScope = null) =>
            new LoadFromWorld(tracking, registry, region, gameDataVersion, worldIdentityUtf8, history, warnAt, limit, provider, delta, migrationScope);

        internal static LoadResult RunSynchronously(IStage<LoadReadRequest, LoadResult> pipeline,
            LoadReadRequest request, StageServices services)
        {
            try { return SyncDriver.Drive(pipeline, request, services); }
            catch (OperationCanceledException) when (services.Gate.IsCancellationRequested)
            {
                return new LoadResult(ResultKind.Canceled, warnings: services.GetWarnings(), diagnostics: services.GetDiagnostics());
            }
        }

        internal static LoadResult ResolveFailure(Exception error, StageServices services)
        {
            if (error is OperationCanceledException && services.Gate.IsCancellationRequested)
                return new LoadResult(ResultKind.Canceled, warnings: services.GetWarnings(), diagnostics: services.GetDiagnostics());

            FailureKind failure;
            var code = DiagnosticCode.Other;
            string stage = "Load validation";
            if (error is PipelineFailureException pipeline)
                ErrorCodeMapper.Map(pipeline.ErrorCode, applying: false, out failure, out code);
            else failure = FailureKind.ValidationFailed;

            services.Diagnostics.AddDiagnostic(new DiagnosticItem(code, $"{error.GetType().Name}: {error.Message}",
                null, DiagnosticTarget.ForSection(stage)));
            return new LoadResult(ResultKind.Failure, failure, services.GetWarnings(), services.GetDiagnostics());
        }

        internal static IStage<LoadReadRequest, LoadResult> Create(IStage<LoadReadRequest, PreparedLoad> preparation,
            ApplyPreparedLoadStage apply)
        {
            return Pipeline.Pipeline.Begin(preparation).Then(apply).Then(new CollectResultStage());
        }

        private sealed class LoadFromWorld : IStage<LoadReadRequest, LoadResult>
        {
            private readonly TrackingCoordinator _tracking;
            private readonly CompiledRegistry _registry;
            private readonly RestoreRegion _region;
            private readonly ushort _gameDataVersion;
            private readonly byte[] _worldIdentityUtf8;
            private readonly LockSchemaLayouts _history;
            private readonly int _warnAt;
            private readonly int _limit;
            private readonly Func<StoredPersistentId, Entity> _provider;
            private readonly Func<StageServices, EntityManager, ILoadDeltaPlanner> _delta;
            private readonly string _migrationScope;

            internal LoadFromWorld(TrackingCoordinator tracking, CompiledRegistry registry, RestoreRegion region, ushort gameDataVersion,
                byte[] worldIdentityUtf8, LockSchemaLayouts history, int warnAt, int limit,
                Func<StoredPersistentId, Entity> provider, Func<StageServices, EntityManager, ILoadDeltaPlanner> delta, string migrationScope)
            {
                _tracking = tracking;
                _registry = registry;
                _region = region;
                _gameDataVersion = gameDataVersion;
                _worldIdentityUtf8 = worldIdentityUtf8;
                _history = history;
                _warnAt = warnAt;
                _limit = limit;
                _provider = provider;
                _delta = delta;
                _migrationScope = migrationScope;
            }

            public IStageRun<LoadResult> Start(in LoadReadRequest input, StageServices services)
            {
                using var timing = StartWork.Auto();
                services.Gate.ThrowIfCancellationRequested();
                services.RestrictedRestoreRegion = _region.DeletePolicy != DeletePolicy.FullRestore || !_region.Match.IsEmpty;
                World world = _tracking.World;
                var manager = EcsWorld.GetEntityManager(world);
                LoadTrackingProjection tracking;
                using (TrackingWork.Auto())
                    tracking = _tracking.CaptureLoadProjection();
                var snapshot = LoadStartSnapshot.Capture(manager, _tracking.PiState, services.Buffers,
                    in _region, in services.Registry, tracking, _tracking.TrackedMappingTargets);
                var schedulers = _registry.Schedulers;
                var preparation = LoadPreparationPipeline.Create(_gameDataVersion, _worldIdentityUtf8, _history,
                    schedulers, manager, _tracking.PiState, snapshot, _provider, _registry.MigrationSchedulers,
                    _delta?.Invoke(services, manager), _migrationScope);
                var apply = new ApplyPreparedLoadStage(manager, _tracking.PiState, snapshot,
                    _region.DeletePolicy, _warnAt, _limit, schedulers);
                return new WorldBoundLoad(_tracking, Create(preparation, apply).Start(in input, services), services);
            }
        }

        private sealed class WorldBoundLoad : IStageRun<LoadResult>
        {
            private readonly TrackingCoordinator _tracking;
            private readonly IStageRun<LoadResult> _run;
            private readonly StageServices _services;
            private bool _worldLost;

            internal WorldBoundLoad(TrackingCoordinator tracking, IStageRun<LoadResult> run, StageServices services)
            {
                _tracking = tracking;
                _run = run;
                _services = services;
            }

            public JobHandle PendingJobs => _run.PendingJobs;
            public Action PendingWork => _run.PendingWork;
            public LoadResult Output => _worldLost
                ? new LoadResult(ResultKind.Failure, FailureKind.ContractViolation, _services.GetWarnings(), _services.GetDiagnostics())
                : _run.Output;

            public StageWait Poll()
            {
                if (EcsWorld.IsCreated(_tracking.World))
                {
                    var wait = _run.Poll();
                    if (wait == StageWait.None && _services.RequiresFullRestore && _run.Output.IsSuccess)
                        _tracking.RequireFullRestore();
                    return wait;
                }
                _worldLost = true;
                _services.Diagnostics.AddDiagnostic(new DiagnosticItem(DiagnosticCode.Other,
                    "The World was disposed before Load could apply the data.", null, DiagnosticTarget.ForSection("World")));
                return StageWait.None;
            }
        }

        private sealed class CollectResultStage : IStage<AppliedLoad, LoadResult>
        {
            public IStageRun<LoadResult> Start(in AppliedLoad input, StageServices services)
            {
                using var timing = ResultWork.Auto();
                var warnings = services.GetWarnings();
                var kind = input.Outcome.Kind;
                if (kind == ResultKind.Success && warnings.Length != 0)
                    kind = ResultKind.SuccessWithWarnings;

                var result = new LoadResult(kind, input.Outcome.FailedStep.FailureKind, warnings,
                    services.GetDiagnostics(), input.Mappings);
                return new CompletedLoad(result);
            }
        }

        private sealed class CompletedLoad : IStageRun<LoadResult>
        {
            internal CompletedLoad(LoadResult result) => Output = result;

            public JobHandle PendingJobs => default;
            public Action PendingWork => null;
            public LoadResult Output { get; }

            public StageWait Poll() => StageWait.None;
        }
    }
}
