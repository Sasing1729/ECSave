using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using ECSave.Application.Apply;
using ECSave.Application.Diagnostics;
using ECSave.Application.Execution;
using ECSave.Application.Pipeline;
using ECSave.Application.Tracking;
using ECSave.Dod.Store;
using ECSave.Registration;
using Unity.Entities;
using Unity.Jobs;
using Unity.Profiling;

namespace ECSave.Application.Load
{
    internal readonly struct AppliedLoad
    {
        internal readonly ApplyOutcome Outcome;
        internal readonly PostLoadMappings Mappings;

        internal AppliedLoad(ApplyOutcome outcome, PostLoadMappings mappings = null)
        {
            Outcome = outcome;
            Mappings = mappings;
        }
    }

    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
    internal sealed class ApplyPreparedLoadStage : IStage<PreparedLoad, AppliedLoad>
    {
        internal static readonly ProfilerMarker PiPreparationWork = new ProfilerMarker("ECSave.Load.L6.PiPreparation");
        internal static readonly ProfilerMarker PiCopyWork = new ProfilerMarker("ECSave.Load.L6.PiCopy");
        internal static readonly ProfilerMarker TypeRemovalPlanningWork = new ProfilerMarker("ECSave.Load.L6.TypeRemovals");
#if ENABLE_PROFILER
        [ThreadStatic] internal static Action<string, long> PlanTiming;
        private readonly Action<string, long> _planTiming = PlanTiming;
#endif
        private readonly EntityManager _manager;
        private readonly PiStateManager _state;
        private readonly LoadStartSnapshot _snapshot;
        private readonly DeletePolicy _policy;
        private readonly int _warnAt;
        private readonly int _limit;
        private readonly IReadOnlyList<IKernelScheduler> _schedulers;

        internal ApplyPreparedLoadStage(EntityManager manager, PiStateManager state, LoadStartSnapshot snapshot,
            DeletePolicy policy, int warnAt, int limit, IReadOnlyList<IKernelScheduler> schedulers)
        {
            _manager = manager;
            _state = state;
            _snapshot = snapshot;
            _policy = policy;
            _warnAt = warnAt;
            _limit = limit;
            _schedulers = schedulers;
        }

        internal static readonly ProfilerMarker StageWork = new ProfilerMarker("ECSave.Load.ApplyStage");

        public IStageRun<AppliedLoad> Start(in PreparedLoad input, StageServices services)
        {
            using var measurement = StageWork.Auto();
            var prepared = input;
            Func<BufferScope, PiSlotSnapshot> captureSlots = null;
            Func<PiSlotSnapshot, FullStatePlan> prepareFullState = null;
            if (input.Delta == null && input.BaseStateApplyCheck == null)
            {
                if (input.UsesAutomaticMapping && input.Replacements.Count == 0)
                    captureSlots = storage => _snapshot.AutoBindings.CaptureForApply(_state, storage);
                prepareFullState = slots => PrepareFullState(prepared, services, slots);
            }
            return new Run(captureSlots, prepareFullState, plan => Apply(prepared, services, plan), services);
        }

        private FullStatePlan PrepareFullState(PreparedLoad input, StageServices services, PiSlotSnapshot slots)
        {
            long previous = 0;
            RecordInterval(ref previous, null);
            var coverage = _policy == DeletePolicy.Merge ? null : new UpdateTypeCoverage(services.Registry.TypeCount);
            var plan = LoadEntityPlan.CreateActions(input, _snapshot, _policy, services.Buffers, coverage);
            RecordInterval(ref previous, "actions");
            var changes = slots.IsCreated ? LoadPiChanges.TryBuildWithoutDeletions(input, in plan, services.Buffers) : null;
            RecordInterval(ref previous, "changes");
            ApplyPiStateAndTrackingMarkersStep.PiExpectations? expectations = null;
            var bindings = changes == null ? null : ExistingBindingBatch.TryReuseOriginals(in plan, input.SavedEntities,
                changes, _snapshot.AutoBindings, slots, _snapshot.Tracking, services.Buffers, out expectations,
                input.Mapping.OriginalByRow);
            RecordInterval(ref previous, "reuse");
            if (changes != null && bindings == null)
                expectations = ApplyPiStateAndTrackingMarkersStep.CollectExpectations(changes, slots);
            RecordInterval(ref previous, "expectations");
            var deletion = changes == null ? new DeleteEntitiesStep(in plan, services.Buffers)
                : DeleteEntitiesStep.Empty(services.Buffers);
            RecordInterval(ref previous, "deletions");
            ApplyPiStateAndTrackingMarkersStep.UndoBuffers undo = default;
            if (changes != null)
            {
                try { undo = new ApplyPiStateAndTrackingMarkersStep.UndoBuffers(services.Buffers, changes.Count); }
                catch (OutOfMemoryException) { throw new PipelineFailureException(StoredErrorCode.SyncFailed); }
            }
            RecordInterval(ref previous, "undo");
            bindings ??= expectations is ApplyPiStateAndTrackingMarkersStep.PiExpectations captured &&
                captured.Updates == plan.Entries.Length && plan.Entries.Length >= 128
                ? ExistingBindingBatch.TryPrepare(in plan, input.SavedEntities, changes, captured.Expected,
                    _snapshot.AutoBindings, _snapshot.Tracking, services.Buffers)
                : null;
            RecordInterval(ref previous, "bindings");
            var values = input.PrepareComponentAndBufferValues(_schedulers, services.Options.FixedTypeRepair, services.Buffers,
                bindings?.Targets ?? default);
            RecordInterval(ref previous, "values");
            return new FullStatePlan(in plan, changes, expectations, values, deletion, coverage, undo, bindings);
        }

        [System.Diagnostics.Conditional("ENABLE_PROFILER")]
        private void RecordInterval(ref long previous, string name)
        {
#if ENABLE_PROFILER
            if (_planTiming == null) return;
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            if (name != null) _planTiming(name, now - previous);
            previous = now;
#endif
        }

        private AppliedLoad Apply(PreparedLoad input, StageServices services, FullStatePlan? preparedPlan)
        {
            if (services.Gate.IsCancellationRequested)
                return new AppliedLoad(new ApplyOutcome(ResultKind.Canceled));
            var diagnostics = services.Diagnostics;
            if (input.BaseStateApplyCheck?.IsCurrent(diagnostics) == false ||
                input.Delta?.PrefabGenerationCheck?.IsCurrent(diagnostics) == false)
                return new AppliedLoad(new ApplyOutcome(ResultKind.Failure,
                    StepResult.Failed(FailureKind.BaseStateUnavailable, StoredErrorCode.BaseStateMissing)));

            var buffers = services.Buffers;
            var registry = services.Registry;
            LoadMappingValidation.RevalidateSingletonTargets(_manager, _state, input, in registry, diagnostics);
            var plan = preparedPlan?.Plan ?? LoadEntityPlan.CreateActions(input, _snapshot, _policy, buffers);
            using (TypeRemovalPlanningWork.Auto())
                LoadEntityPlan.PlanTypeRemovals(_manager, input, _policy, in registry, buffers, ref plan, preparedPlan?.Coverage);
            ApplyPiStateAndTrackingMarkersStep piStep;
            using (PiPreparationWork.Auto())
            {
                var changes = preparedPlan?.Changes ?? LoadPiChanges.Build(_manager, _state, input, in plan);
                var pi = ApplyPiStateAndTrackingMarkersStep.Prepare(_state, in plan, changes, input.Replacements,
                    _warnAt, _limit, buffers, diagnostics, in registry, out piStep,
                    _snapshot.Tracking, input.UsesAutomaticMapping ? _snapshot.AutoBindings : null, preparedPlan?.Expectations,
                    preparedPlan?.Undo ?? default, preparedPlan?.Bindings);
                if (!pi.Succeeded) return new AppliedLoad(new ApplyOutcome(ResultKind.Failure, pi));
            }

            var values = preparedPlan?.Values ?? input.PrepareComponentAndBufferValues(_schedulers, services.Options.FixedTypeRepair, buffers);
            var grouped = new LoadGroupedValuePlan(input, _schedulers);
            var validation = new ValidateRestoredEntitiesStep(_state, in plan, input.SavedEntities,
                services.Options.CollectPostLoadMappings, input.Mapping.KeepRuntimeIdentity.AsReadOnly(), preparedPlan?.Bindings);
            var createBaseMembers = input.Delta?.PrepareCreation?.Invoke(plan);
            var rebind = input.Delta?.RebindPrefab;
            var outcome = LoadApplyRunner.Run(_manager, services.Gate, diagnostics, in plan, in registry, buffers,
                null, createBaseMembers, rebind == null ? Array.Empty<IApplyStep>() : new[] { rebind },
                values: values.Sections.Count == 0 ? null : values,
                validateRestoredEntities: validation, prepareGroups: context => grouped.Prepare(context, in plan, in registry, buffers),
                piState: piStep, preparedDeletion: preparedPlan?.Deletion);
            return new AppliedLoad(outcome, validation.Mappings);
        }

        private readonly struct FullStatePlan
        {
            internal readonly ApplyPlan Plan;
            internal readonly IReadOnlyList<LoadPiChange> Changes;
            internal readonly ApplyPiStateAndTrackingMarkersStep.PiExpectations? Expectations;
            internal readonly LoadValueApplyPlan Values;
            internal readonly DeleteEntitiesStep Deletion;
            internal readonly UpdateTypeCoverage Coverage;
            internal readonly ApplyPiStateAndTrackingMarkersStep.UndoBuffers Undo;
            internal readonly ExistingBindingBatch Bindings;

            internal FullStatePlan(in ApplyPlan plan, IReadOnlyList<LoadPiChange> changes,
                ApplyPiStateAndTrackingMarkersStep.PiExpectations? expectations, LoadValueApplyPlan values, DeleteEntitiesStep deletion,
                UpdateTypeCoverage coverage, ApplyPiStateAndTrackingMarkersStep.UndoBuffers undo, ExistingBindingBatch bindings)
            {
                Plan = plan;
                Changes = changes;
                Expectations = expectations;
                Values = values;
                Deletion = deletion;
                Coverage = coverage;
                Undo = undo;
                Bindings = bindings;
            }
        }

        private sealed class Run : IStageRun<AppliedLoad>
        {
            private readonly Func<BufferScope, PiSlotSnapshot> _captureSlots;
            private Func<PiSlotSnapshot, FullStatePlan> _prepare;
            private Func<FullStatePlan?, AppliedLoad> _apply;
            private readonly StageServices _services;
            private FullStatePlan? _prepared;
            private PiSlotSnapshot _slots;
            private BufferScope _slotStorage;
            private ExceptionDispatchInfo _preparationFailure;

            internal Run(Func<BufferScope, PiSlotSnapshot> captureSlots, Func<PiSlotSnapshot, FullStatePlan> prepare,
                Func<FullStatePlan?, AppliedLoad> apply, StageServices services)
            {
                _captureSlots = captureSlots;
                _prepare = prepare;
                _apply = apply;
                _services = services;
            }

            public JobHandle PendingJobs => default;
            public Action PendingWork => _prepare == null ? null : PreparePlan;
            public AppliedLoad Output { get; private set; }

            public StageWait Poll()
            {
                using var measurement = StageWork.Auto();
                if (_apply == null) return StageWait.None;
                try
                {
                    if (_prepare != null)
                    {
                        if (_captureSlots != null)
                        {
                            using (PiPreparationWork.Auto())
                            using (PiCopyWork.Auto())
                            {
                                _slotStorage = _services.Buffers.Own(new BufferScope());
                                _slots = _captureSlots(_slotStorage);
                            }
                        }
                        return StageWait.Offload;
                    }
                    _preparationFailure?.Throw();
                    Output = _apply(_prepared);
                }
                catch (Exception error) when (error is not (PipelineFailureException or OperationCanceledException))
                {
                    _services.Diagnostics.AddDiagnostic(new DiagnosticItem(DiagnosticCode.Other,
                        $"{error.GetType().Name}: {error.Message}", null, DiagnosticTarget.ForSection("Load apply")));
                    Output = new AppliedLoad(new ApplyOutcome(ResultKind.Failure,
                        StepResult.Failed(FailureKind.ApplyFailed, StoredErrorCode.ApplyError)));
                }
                _apply = null;
                return StageWait.None;
            }

            private void PreparePlan()
            {
                try { _prepared = _prepare(_slots); }
                catch (Exception error) { _preparationFailure = ExceptionDispatchInfo.Capture(error); }
                finally
                {
                    _slotStorage?.Dispose();
                    _slotStorage = null;
                    _slots = default;
                    _prepare = null;
                }
            }
        }
    }
}
