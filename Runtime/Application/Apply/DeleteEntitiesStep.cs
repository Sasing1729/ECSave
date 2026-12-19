using System;
using System.Collections.Generic;
using ECSave.Application.Diagnostics;
using ECSave.Application.Execution;
using ECSave.Dod.Store;
using ECSave.EcsGateway.Managed;
using Unity.Collections;
using Unity.Entities;

namespace ECSave.Application.Apply
{
    /// <summary>The exact entities scheduled for A8. Both validation passes use the same set.</summary>
    internal sealed class DeleteEntitiesStep : IIrreversibleStep
    {
        private readonly NativeArray<PlanEntry> _entries;
        private readonly HashSet<Entity> _targets = new HashSet<Entity>();
        private readonly NativeArray<Entity> _ordered;
        private readonly NativeArray<Entity> _scratch;

        private DeleteEntitiesStep(BufferScope buffers) => _ordered = buffers.AllocateArray<Entity>(0);

        internal static DeleteEntitiesStep Empty(BufferScope buffers) => new DeleteEntitiesStep(buffers);

        internal DeleteEntitiesStep(in ApplyPlan plan, BufferScope buffers)
        {
            _entries = plan.Entries;
            var ordered = new List<Entity>();
            foreach (var entry in _entries)
                if (entry.Action == PlanAction.Delete && _targets.Add(entry.Target)) ordered.Add(entry.Target);
            _ordered = buffers.AllocateArray<Entity>(ordered.Count);
            _scratch = ordered.Count == 0 ? default : buffers.AllocateArray<Entity>(ordered.Count);
            var targetArray = _ordered;
            for (int i = 0; i < ordered.Count; i++) targetArray[i] = ordered[i];
        }

        internal StepResult Validate(ApplyContext context, string stage)
        {
            foreach (var root in _ordered)
            {
                if (root == Entity.Null || !EcsStructural.IsLiveLoadTarget(context.Manager, root))
                    return Fail(context.Diagnostics, stage, $"The planned deletion target {Describe(root)} is no longer live.");

                // Checking each scheduled root also checks the full cascade, including nested groups.
                var members = EcsStructural.GetLinkedDeletionMembers(context.Manager, root);
                for (int i = 0; i < members.Length; i++)
                {
                    var member = members[i];
                    if (!_targets.Contains(member) && member != Entity.Null && EcsStructural.EntityExists(context.Manager, member))
                        return Fail(context.Diagnostics, stage, $"Deleting {Describe(root)} would also delete {Describe(member)}. {ReasonToKeep(member)}");
                }
            }
            return StepResult.Success;
        }

        public void Apply(ApplyContext context)
        {
            if (_ordered.Length != 0)
                EcsStructural.DeleteLoadTargets(context.Manager, in context.Section, _ordered, _scratch);
        }

        private string ReasonToKeep(Entity member)
        {
            foreach (var entry in _entries)
            {
                if (entry.Target != member) continue;
                if (entry.Action == PlanAction.Update) return "The load plan updates and retains that entity.";
                if (entry.Action == PlanAction.Create) return "The load plan creates and retains that entity.";
                if (entry.Action == PlanAction.Skip) return "The load plan skips that entity.";
            }
            return "That entity is outside the deletion plan.";
        }

        private static string Describe(Entity entity) => $"Entity({entity.Index}:{entity.Version})";

        private static StepResult Fail(IDiagnosticsSink diagnostics, string stage, string message)
        {
            diagnostics.AddDiagnostic(new DiagnosticItem(DiagnosticCode.InvalidMapping, message,
                "Review the restoration region and linked entities.", DiagnosticTarget.ForSection(stage)));
            return StepResult.Failed(FailureKind.ValidationFailed, StoredErrorCode.MappingInvalid);
        }
    }

    internal sealed class ValidateDeletionPlanStep : IApplyStep
    {
        private readonly DeleteEntitiesStep _deletion;

        internal ValidateDeletionPlanStep(DeleteEntitiesStep deletion) => _deletion = deletion;

        public StepResult Apply(ApplyContext context) => _deletion.Validate(context, "A7");

        public void Undo(ApplyContext context) { }
    }
}
