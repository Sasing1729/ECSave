using System;
using System.Collections.Generic;
using ECSave.Application.Diagnostics;
using ECSave.EcsGateway.Managed;
using ECSave.Model;
using ECSave.Application.Pipeline;
using ECSave.Application.Tracking;
using Unity.Jobs;
using Unity.Profiling;

namespace ECSave.Application.Save
{
    internal sealed class SynchronizeSaveTrackingStage : IStage<TrackingCoordinator, PiStateManager>
    {
        internal static readonly ProfilerMarker Work = new ProfilerMarker("ECSave.Save.S1.TrackingSync");
        private readonly IReadOnlyCollection<Type> _ignoredTypes;
        private readonly SaveRuntimeSettings _settings;

        internal SynchronizeSaveTrackingStage(IReadOnlyCollection<Type> ignoredTypes = null, SaveRuntimeSettings? settings = null)
        {
            _ignoredTypes = ignoredTypes;
            _settings = settings ?? SaveRuntimeSettings.Default;
        }

        public IStageRun<PiStateManager> Start(in TrackingCoordinator input, StageServices services) =>
            new Run(input, services, _ignoredTypes, _settings);

        private sealed class Run : IStageRun<PiStateManager>
        {
            private readonly TrackingCoordinator _tracking;
            private readonly StageServices _services;
            private readonly IReadOnlyCollection<Type> _ignoredTypes;
            private readonly SaveRuntimeSettings _settings;

            internal Run(TrackingCoordinator tracking, StageServices services, IReadOnlyCollection<Type> ignoredTypes, SaveRuntimeSettings settings)
            {
                _tracking = tracking;
                _services = services;
                _ignoredTypes = ignoredTypes;
                _settings = settings;
            }

            public JobHandle PendingJobs => default;
            public Action PendingWork => null;
            public PiStateManager Output { get; private set; }

            public StageWait Poll()
            {
                if (Output != null) return StageWait.None;

                using var timing = Work.Auto();
                _tracking.SynchronizeForSerialization();
                _services.RequiresFullRestore = _tracking.RequiresFullRestore;
                if (_services.BaseSourceSave != null && _services.BaseSourceSave.CountUnrecorded() != 0)
                    throw new PipelineFailureException(StoredErrorCode.BaseStateMissing);

                int count = _tracking.PiState.Count;
                if (count > _settings.CapacityLimit && _settings.FailOnCapacityExceeded)
                    throw new PipelineFailureException(StoredErrorCode.CapacityExceeded);
                if (count >= _settings.CapacityWarnAt)
                {
                    bool reachedLimit = count >= _settings.CapacityLimit;
                    _services.Diagnostics.AddWarning(new WarningItem(
                        reachedLimit ? WarningCode.CapacityLimitReached : WarningCode.CapacityThresholdReached,
                        WarningSeverity.RecommendedFix, $"PI count is {count}.", "PI state",
                        "Review the retained PI count and configured thresholds."));
                }
                if (_services.Options.DetectUnregisteredTypes && UnregisteredTypeDiagnostics.IsEnabled)
                {
                    var manager = EcsWorld.GetEntityManager(_tracking.World);
                    UnregisteredTypeDiagnostics.Collect(manager, _services.Registry, _ignoredTypes,
                        _services.Diagnostics, UnregisteredTypeCatalog.Classify);
                }
                Output = _tracking.PiState;
                return StageWait.None;
            }
        }
    }
}
