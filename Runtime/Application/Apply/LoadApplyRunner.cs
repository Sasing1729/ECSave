using System;
using System.Collections.Generic;
using ECSave.Application.Diagnostics;
using ECSave.Application.Execution;
using ECSave.Dod.Store;
using ECSave.EcsGateway.Managed;
using ECSave.Registration;
using Unity.Entities;
using Unity.Profiling;

namespace ECSave.Application.Apply
{
    internal readonly struct ApplyGroupPreparation
    {
        internal readonly RestoreOriginalChunkValuesStep Original;
        internal readonly ApplySharedAndChunkValuesStep Writes;

        internal ApplyGroupPreparation(RestoreOriginalChunkValuesStep original, ApplySharedAndChunkValuesStep writes)
        {
            Original = original;
            Writes = writes;
        }
    }

    /// <summary>Runs the synchronous Load apply interval once L6 has produced its plan.</summary>
    internal static class LoadApplyRunner
    {
        internal static readonly ProfilerMarker Work = new ProfilerMarker("ECSave.Load.Apply");
        internal static readonly ProfilerMarker Revalidate = new ProfilerMarker("ECSave.Load.Apply.Revalidate");
        internal static readonly ProfilerMarker Prepare = new ProfilerMarker("ECSave.Load.Apply.Prepare");
        internal static readonly ProfilerMarker PrepareGroups = new ProfilerMarker("ECSave.Load.Apply.PrepareGroups");
        internal static readonly ProfilerMarker PrepareTypes = new ProfilerMarker("ECSave.Load.Apply.PrepareTypes");
        internal static readonly ProfilerMarker AddTypes = new ProfilerMarker("ECSave.Load.Apply.AddTypes");
        internal static readonly ProfilerMarker BackupValues = new ProfilerMarker("ECSave.Load.Apply.BackupValues");
        internal static readonly ProfilerMarker WriteValues = new ProfilerMarker("ECSave.Load.Apply.WriteValues");
        internal static readonly ProfilerMarker Bind = new ProfilerMarker("ECSave.Load.Apply.Bind");
        internal static readonly ProfilerMarker Verify = new ProfilerMarker("ECSave.Load.Apply.Verify");

        internal static ApplyOutcome Run(EntityManager manager, CancellationGate gate,
            IDiagnosticsSink diagnostics, Func<ApplyContext, RestoreOriginalChunkValuesStep> captureOriginalChunkValues,
            IReadOnlyList<IApplyStep> reversible, IIrreversibleStep deletion)
        {
            if (captureOriginalChunkValues == null) throw new ArgumentNullException(nameof(captureOriginalChunkValues));
            if (reversible == null) throw new ArgumentNullException(nameof(reversible));
            return Run(manager, gate, diagnostics, context => PrepareSteps(context, captureOriginalChunkValues, reversible),
                deletion, context => ValidatePiPlan(context, reversible));
        }

        internal static ApplyOutcome Run(EntityManager manager, CancellationGate gate,
            IDiagnosticsSink diagnostics, in ApplyPlan plan, in CompiledRegistryView registry, BufferScope buffers,
            Func<ApplyContext, RestoreOriginalChunkValuesStep> captureOriginalChunkValues, IApplyStep baseSourceCreation,
            IReadOnlyList<IApplyStep> afterSharedAndChunkValues, IIrreversibleStep deletion = null,
            Func<int, IGroupedValueWriter> getRemovalSharedWriter = null, LoadValueApplyPlan values = null,
            ValidateRestoredEntitiesStep validateRestoredEntities = null, Func<ApplyContext, ApplyGroupPreparation> prepareGroups = null,
            ApplyPiStateAndTrackingMarkersStep piState = null, DeleteEntitiesStep preparedDeletion = null)
        {
            if (captureOriginalChunkValues == null && prepareGroups == null) throw new ArgumentNullException(nameof(captureOriginalChunkValues));
            if (afterSharedAndChunkValues == null) throw new ArgumentNullException(nameof(afterSharedAndChunkValues));
            if (gate?.IsCancellationRequested == true)
            {
                var canceled = new ApplyOutcome(ResultKind.Canceled);
                validateRestoredEntities?.Publish(canceled);
                return canceled;
            }
            var applyPlan = plan;
            var typeRegistry = registry;
            var plannedDeletion = preparedDeletion ?? new DeleteEntitiesStep(in applyPlan, buffers);
            var outcome = Run(manager, gate, diagnostics, context =>
            {
                ApplyGroupPreparation grouped;
                using (PrepareGroups.Auto())
                    grouped = prepareGroups == null
                        ? new ApplyGroupPreparation(captureOriginalChunkValues(context), null) : prepareGroups(context);
                var steps = new List<IApplyStep>(afterSharedAndChunkValues.Count + 8);
                var valueStep = values == null ? null :
                    new ApplyComponentAndBufferValuesStep(context.Manager, in applyPlan, in typeRegistry, values, buffers);
                using (PrepareTypes.Auto())
                {
                    if (valueStep?.HasCompleteUpdateBackup != true || !LoadTypeSteps.OnlyRequiresCapturedTypes(in applyPlan, values.Sections))
                    {
                        var types = new LoadTypeSteps(context.Manager, in applyPlan, in typeRegistry, buffers);
                        steps.Add(types.CreateEntities);
                        if (types.NeedsBaseSourceCreation)
                            steps.Add(baseSourceCreation ?? throw new InvalidOperationException("A1 has no Base Source creation step."));
                        steps.Add(types.AddMissingTypes);
                        steps.Add(new RemovePlannedTypesStep(context.Manager, in applyPlan, in typeRegistry, buffers, getRemovalSharedWriter));
                    }
                }
                if (valueStep != null) steps.Add(valueStep);
                if (piState != null) steps.Add(piState);
                if (grouped.Writes != null) steps.Add(grouped.Writes);
                steps.AddRange(afterSharedAndChunkValues);
                if (validateRestoredEntities != null) steps.Add(validateRestoredEntities);
                steps.Add(new ValidateDeletionPlanStep(plannedDeletion));
                return PrepareSteps(grouped.Original, steps);
            }, deletion ?? plannedDeletion, context =>
            {
                var result = piState == null ? StepResult.Success : piState.ValidateBeforeApply(context);
                return result.Succeeded ? plannedDeletion.Validate(context, "L6") : result;
            });
            validateRestoredEntities?.Publish(outcome);
            return outcome;
        }

        private static StepResult ValidatePiPlan(ApplyContext context, IReadOnlyList<IApplyStep> steps)
        {
            foreach (var step in steps)
            {
                if (step is not ApplyPiStateAndTrackingMarkersStep pi) continue;
                var result = pi.ValidateBeforeApply(context);
                if (!result.Succeeded) return result;
            }
            return StepResult.Success;
        }

        private static IReadOnlyList<IApplyStep> PrepareSteps(ApplyContext context,
            Func<ApplyContext, RestoreOriginalChunkValuesStep> captureOriginalChunkValues, IReadOnlyList<IApplyStep> reversible) =>
            PrepareSteps(captureOriginalChunkValues(context), reversible);

        private static IReadOnlyList<IApplyStep> PrepareSteps(RestoreOriginalChunkValuesStep original,
            IReadOnlyList<IApplyStep> reversible)
        {
            var steps = new IApplyStep[reversible.Count + 1];
            steps[0] = original ?? throw new InvalidOperationException("A0 did not prepare the original values.");
            for (int i = 0; i < reversible.Count; i++)
                steps[i + 1] = reversible[i] ?? throw new InvalidOperationException("An apply step is missing.");
            return steps;
        }

        private static ApplyOutcome Run(EntityManager manager, CancellationGate gate,
            IDiagnosticsSink diagnostics, Func<ApplyContext, IReadOnlyList<IApplyStep>> prepare,
            IIrreversibleStep deletion, Func<ApplyContext, StepResult> validate = null)
        {
            if (gate == null) throw new ArgumentNullException(nameof(gate));
            if (diagnostics == null) throw new ArgumentNullException(nameof(diagnostics));
            if (deletion == null) throw new ArgumentNullException(nameof(deletion));
            if (!gate.TryClose()) return new ApplyOutcome(ResultKind.Canceled);

            using var timing = Work.Auto();
            ApplyContext context;
            IReadOnlyList<IApplyStep> steps;
            try
            {
                var section = EcsStructural.BeginApplySection(manager);
                context = new ApplyContext(manager, in section, diagnostics);
                if (validate != null)
                {
                    var result = validate(context);
                    if (!result.Succeeded) return new ApplyOutcome(ResultKind.Failure, result);
                }
                using (Prepare.Auto()) steps = prepare(context);
            }
            catch (Exception error)
            {
                diagnostics.AddDiagnostic(new DiagnosticItem(DiagnosticCode.Other,
                    $"A0 failed: {error.Message}", "Review the failing apply preparation.", DiagnosticTarget.ForSection("A0")));
                return new ApplyOutcome(ResultKind.Failure, StepResult.Failed(FailureKind.ApplyFailed, StoredErrorCode.ApplyError));
            }

            return new ApplyExecutor().Run(steps, deletion, context);
        }
    }
}
