using System;
using System.Collections.Generic;
using ECSave.Application.Diagnostics;
using ECSave.EcsGateway.Unmanaged;
using Unity.Entities;

namespace ECSave.Application.Apply
{
    internal readonly struct ApplyContext
    {
        internal readonly EntityManager Manager;
        internal readonly ApplySection Section;
        internal readonly IDiagnosticsSink Diagnostics;

        internal ApplyContext(EntityManager manager, in ApplySection section, IDiagnosticsSink diagnostics)
        {
            Manager = manager;
            Section = section;
            Diagnostics = diagnostics ?? throw new ArgumentNullException(nameof(diagnostics));
        }
    }

    internal readonly struct StepResult
    {
        internal FailureKind? FailureKind { get; }
        internal StoredErrorCode? ErrorCode { get; }
        internal bool Succeeded => !FailureKind.HasValue;

        private StepResult(FailureKind failure, StoredErrorCode error)
        {
            FailureKind = failure;
            ErrorCode = error;
        }

        internal static StepResult Success => default;
        internal static StepResult Failed(FailureKind failure, StoredErrorCode error) => new StepResult(failure, error);
    }

    internal interface IApplyStep
    {
        StepResult Apply(ApplyContext context);
        void Undo(ApplyContext context);
    }

    internal interface IIrreversibleStep
    {
        void Apply(ApplyContext context);
    }

    internal readonly struct ApplyOutcome
    {
        internal ResultKind Kind { get; }
        internal StepResult FailedStep { get; }

        internal ApplyOutcome(ResultKind kind, StepResult failedStep = default)
        {
            Kind = kind;
            FailedStep = failedStep;
        }
    }

    internal sealed class ApplyExecutor
    {
        internal ApplyOutcome Run(IReadOnlyList<IApplyStep> reversible, IIrreversibleStep irreversible,
            ApplyContext context)
        {
            if (reversible == null) throw new ArgumentNullException(nameof(reversible));
            if (irreversible == null) throw new ArgumentNullException(nameof(irreversible));
            if (context.Diagnostics == null) throw new ArgumentException("Diagnostics are required.", nameof(context));
            for (int i = 0; i < reversible.Count; i++)
                if (reversible[i] == null) throw new ArgumentException("An apply step is missing.", nameof(reversible));

            for (int i = 0; i < reversible.Count; i++)
            {
                StepResult result;
                try
                {
                    result = reversible[i].Apply(context);
                }
                catch (Exception error)
                {
                    RecordException(context.Diagnostics, $"Apply step {i + 1}", error);
                    result = StepResult.Failed(FailureKind.ApplyFailed, StoredErrorCode.ApplyError);
                }

                if (!result.Succeeded)
                    return RollBack(reversible, i, result, context);
            }

            try
            {
                irreversible.Apply(context);
                return new ApplyOutcome(ResultKind.Success);
            }
            catch (Exception error)
            {
                RecordException(context.Diagnostics, "A8", error);
                return new ApplyOutcome(ResultKind.RollbackFailure,
                    StepResult.Failed(FailureKind.ApplyFailed, StoredErrorCode.ApplyError));
            }
        }

        private static ApplyOutcome RollBack(IReadOnlyList<IApplyStep> reversible, int lastStarted,
            StepResult failure, ApplyContext context)
        {
            var kind = ResultKind.Failure;
            for (int i = lastStarted; i >= 0; i--)
            {
                try
                {
                    reversible[i].Undo(context);
                }
                catch (Exception error)
                {
                    kind = ResultKind.RollbackFailure;
                    RecordException(context.Diagnostics, $"Undo for apply step {i + 1}", error);
                }
            }
            return new ApplyOutcome(kind, failure);
        }

        private static void RecordException(IDiagnosticsSink diagnostics, string step, Exception error) =>
            diagnostics.AddDiagnostic(new DiagnosticItem(DiagnosticCode.Other,
                $"{step} failed: {error.Message}", "Review the failing apply operation.", DiagnosticTarget.ForSection(step)));
    }
}
