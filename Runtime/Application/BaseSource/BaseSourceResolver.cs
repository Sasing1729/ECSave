#if ECSAVE_HAS_UNITASK && !ECSAVE_USE_AWAITABLE
using Cysharp.Threading.Tasks;
#endif
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using ECSave.Application.Diagnostics;
using ECSave.Application.Pipeline;
using ECSave.Application.Registry;
using ECSave.Application.Tracking;
using ECSave.EcsGateway.Managed;
using ECSave.Dod.Validation;
using ECSave.Dod.Store;
using ECSave.Model;
using Unity.Entities;
using UnityEngine;

namespace ECSave.Application.BaseSource
{
    internal sealed class BaseSourceResolver : IBaseStateWaiter, IBaseStateScopeCheck
    {
        private readonly BaseStateRecorder _recorder;
        private readonly BaseSourceSettings _settings;
        private readonly CompiledRegistry _registry;
        private readonly TrackingCoordinator _tracking;
        private readonly Action<bool> _setWaiting;
        private readonly IBaseSourceStreamingProvider _provider;
        private IReadOnlyList<BaseStateSectionKey> _pending;
        private IDiagnosticsSink _diagnostics;
        private bool _requested;
        private SubSceneLoadPreparation _preparation;
        internal IReadOnlyDictionary<BaseStateSectionKey, RecordedBaseState> Snapshots { get; private set; }

        internal BaseSourceResolver(BaseStateRecorder recorder, BaseSourceSettings settings, CompiledRegistry registry,
            TrackingCoordinator tracking, IBaseSourceStreamingProvider provider, Action<bool> setWaiting)
        {
            _recorder = recorder;
            _settings = settings;
            _registry = registry;
            _tracking = tracking;
            _provider = provider;
            _setWaiting = setWaiting;
        }

        StageWait IBaseStateScopeCheck.Check(in SaveDataView data, StageServices services, out IBaseStateApplyCheck applyCheck) =>
            Check(in data, services, out applyCheck, out _, _settings);

        internal StageWait Check(in SaveDataView data, StageServices services, out IBaseStateApplyCheck applyCheck,
            out IReadOnlyDictionary<BaseStateSectionKey, RecordedBaseState> snapshots,
            BaseSourceSettings settings = null, Func<BaseStateSectionKey, RecordedBaseState, Bytes16?> getSectionHash = null)
        {
            _diagnostics = services.Diagnostics;
            var status = BaseStateLoadScope.Prepare(in data, _recorder, services.Buffers, _diagnostics,
                out applyCheck, out snapshots, out _pending);
            switch (status)
            {
                case BaseStateScopeStatus.Available:
                    if (settings != null && !BaseSourceCompatibility.Validate(in data, settings, snapshots,
                        getSectionHash ?? HashSection, _diagnostics))
                        throw new PipelineFailureException(StoredErrorCode.CompatibilityFailed);
                    Snapshots = snapshots;
                    return StageWait.None;
                case BaseStateScopeStatus.Pending: return StageWait.BaseState;
                case BaseStateScopeStatus.InitialStateUnavailable: throw new PipelineFailureException(StoredErrorCode.BaseStateMissing);
                case BaseStateScopeStatus.UnsupportedFormat: throw new PipelineFailureException(StoredErrorCode.UnsupportedFormat);
                default: throw new PipelineFailureException(StoredErrorCode.BaseSourceMissing);
            }
        }

        private Bytes16? HashSection(BaseStateSectionKey key, RecordedBaseState snapshot)
        {
            var registry = _registry.View;
            return BaseStateCanonicalHasher.Compute(key.Section, in snapshot, in registry, _registry.Schedulers, IdentifyReference);
        }

        private BaseStateReference IdentifyReference(Entity entity)
        {
            if (_recorder.TryGetStableReference(entity, out var reference)) return reference;
            return _tracking.TryGetPersistentId(entity, out var id)
                ? new BaseStateReference { Kind = BaseStateReferenceKind.PersistentId, PersistentId = id }
                : default;
        }

        public async ValueTask<StoredErrorCode?> WaitAsync(CancellationToken cancellationToken)
        {
            if (!EcsWorld.IsCreated(_tracking.World)) return null;
            _setWaiting(true);
            try
            {
                if (_provider == null || _requested || _pending.Count == 0)
                {
                    await AsyncExecution.NextFrameAsync(cancellationToken);
                    return null;
                }

                _requested = true;
                using var streamingCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                _preparation = new SubSceneLoadPreparation(_tracking.World, _recorder.Scenes, streamingCancellation.Token);
                var loading = RunProvider(CreateRequests(_pending, _preparation.Origin), streamingCancellation.Token);
                try
                {
                    while (!loading.IsCompleted && EcsWorld.IsCreated(_tracking.World))
                        await AsyncExecution.NextFrameAsync(cancellationToken);
                }
                finally
                {
                    if (!loading.IsCompleted) streamingCancellation.Cancel();
                }

                cancellationToken.ThrowIfCancellationRequested();
                if (!EcsWorld.IsCreated(_tracking.World)) return null;
                var error = await loading;
                await AsyncExecution.MainThreadAsync();
                if (error != null)
                {
                    _diagnostics.AddDiagnostic(new DiagnosticItem(DiagnosticCode.BaseSourceUnresolved,
                        error.Message, null, DiagnosticTarget.ForSection("SubScene streaming")));
                    return StoredErrorCode.BaseSourceMissing;
                }
                foreach (var key in _pending)
                    if (!_recorder.IsSectionLoaded(key)) return StoredErrorCode.BaseSourceMissing;
                return null;
            }
            finally
            {
                await AsyncExecution.MainThreadAsync();
                _preparation?.Close();
                _setWaiting(false);
            }
        }

        internal void FinalizeLoad(LoadResult result, Action<LoadResult> complete)
        {
            if (result.IsSuccess || _preparation?.HasChanges != true)
                complete(result);
            else
                _ = CompleteRollbackAsync(result, complete);
        }

#if ECSAVE_HAS_UNITASK && !ECSAVE_USE_AWAITABLE
        private async UniTask CompleteRollbackAsync(LoadResult result, Action<LoadResult> complete)
#else
        private async Awaitable CompleteRollbackAsync(LoadResult result, Action<LoadResult> complete)
#endif
        {
            string error;
            try { error = await _preparation.RollbackAsync(); }
            catch (Exception failure) { error = failure.Message; }
            if (error != null)
            {
                var diagnostics = new List<DiagnosticItem>(result.Diagnostics)
                {
                    new DiagnosticItem(DiagnosticCode.BaseSourceUnresolved, error,
                        "Recreate the affected World before continuing.", DiagnosticTarget.ForSection("SubScene streaming rollback")),
                };
                result = new LoadResult(ResultKind.RollbackFailure, result.FailureKind ?? FailureKind.BaseSourceUnresolved,
                    result.Warnings, diagnostics.ToArray());
            }
            complete(result);
        }

        private async Task<Exception> RunProvider(IReadOnlyList<SubSceneLoadRequest> requests, CancellationToken cancellationToken)
        {
            try
            {
                await _provider.LoadAsync(requests, cancellationToken);
                return null;
            }
            catch (Exception error) { return error; }
        }

        internal static IReadOnlyList<SubSceneLoadRequest> CreateRequests(IReadOnlyList<BaseStateSectionKey> pending,
            SubSceneLoadRequestOrigin origin = null)
        {
            var requests = new List<SubSceneLoadRequest>();
            int index = 0;
            while (index < pending.Count)
            {
                var first = pending[index];
                var sections = new List<int> { first.Section };
                while (++index < pending.Count && pending[index].SceneGuid == first.SceneGuid &&
                    pending[index].InstanceKey == first.InstanceKey)
                    sections.Add(pending[index].Section);
                requests.Add(new SubSceneLoadRequest(BaseStateStreamingObserver.ToRuntimeGuid(first.SceneGuid),
                    first.InstanceKey, sections.AsReadOnly(), origin));
            }
            return requests.AsReadOnly();
        }
    }
}
