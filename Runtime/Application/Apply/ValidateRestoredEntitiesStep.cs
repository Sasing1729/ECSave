using System.Collections.Generic;
using ECSave.Application.Tracking;
using ECSave.Dod.Store;
using ECSave.Dod.Validation;
using ECSave.EcsGateway.Managed;
using Unity.Collections;
using Unity.Entities;

namespace ECSave.Application.Apply
{
    /// <summary>Checks the restored entities and their saved PI bindings before deletion.</summary>
    internal sealed class ValidateRestoredEntitiesStep : IApplyStep
    {
        private readonly PiStateManager _state;
        private readonly ExistingBindingBatch _bindings;
        private readonly NativeArray<PlanEntry> _entries;
        private readonly NativeArray<SavedEntityRecord>.ReadOnly _savedEntities;
        private readonly NativeArray<byte>.ReadOnly _keepRuntimeIdentity;
        private readonly Dictionary<StoredPersistentId, Entity> _persistent;
        private readonly Dictionary<uint, Entity> _logical;
        private PostLoadMappings _preparedMappings;
        private bool _started;

        internal ValidateRestoredEntitiesStep(PiStateManager state, in ApplyPlan plan, NativeArray<SavedEntityRecord>.ReadOnly savedEntities,
            bool collectMappings, NativeArray<byte>.ReadOnly keepRuntimeIdentity = default, ExistingBindingBatch bindings = null)
        {
            _state = state;
            _bindings = bindings;
            _entries = plan.Entries;
            _savedEntities = savedEntities;
            _keepRuntimeIdentity = keepRuntimeIdentity;
            if (collectMappings)
            {
                _persistent = new Dictionary<StoredPersistentId, Entity>(_entries.Length);
                _logical = new Dictionary<uint, Entity>(_entries.Length);
            }
        }

        internal PostLoadMappings Mappings { get; private set; }

        public StepResult Apply(ApplyContext context)
        {
            using var timing = LoadApplyRunner.Verify.Auto();
            if (_started) return Fail(context, -1, "The sync step has already run.");
            _started = true;
            if (_persistent == null && _bindings?.Matches(context.Manager, _state) == true) return StepResult.Success;
            int count = 0;
            foreach (var entry in _entries)
            {
                if (entry.Action != PlanAction.Create && entry.Action != PlanAction.Update) continue;
                if ((uint)entry.EntityIndex >= (uint)_savedEntities.Length ||
                    entry.Target == Entity.Null || !EcsStructural.EntityExists(context.Manager, entry.Target))
                    return Fail(context, entry.EntityIndex, "The restored entity does not exist or has no saved row.");

                var saved = _savedEntities[entry.EntityIndex];
                if (saved.Exists == 0)
                    return Fail(context, entry.EntityIndex, "A saved row marked absent cannot be restored as a live entity.");
                var id = saved.Id;
                bool keepIdentity = _keepRuntimeIdentity.IsCreated && _keepRuntimeIdentity[entry.EntityIndex] != 0;
                if (!keepIdentity && id.IsValid && (!EcsStructural.TryGetLiveTrackingMarker(context.Manager, entry.Target, out var marker) ||
                    !_state.TryGetTracked(entry.Target, marker.Slot, marker.Generation, out var binding) || binding.Id != id))
                    return Fail(context, entry.EntityIndex, "The saved PI and the restored entity tracking marker do not match.");
                if (!keepIdentity && !id.IsValid && entry.Action != PlanAction.Create)
                    return Fail(context, entry.EntityIndex, "A saved entity without a PI must have been created by this Load.");

                if (_persistent == null) continue;
                if (id.IsValid) _persistent[id] = entry.Target;
                else _logical[saved.LogicalId] = entry.Target;
                count++;
            }

            if (_persistent != null) _preparedMappings = new PostLoadMappings(_persistent, _logical, count);
            return StepResult.Success;
        }

        public void Undo(ApplyContext context) => _preparedMappings = null;

        internal void Publish(ApplyOutcome outcome)
        {
            Mappings = outcome.Kind == ResultKind.Success || outcome.Kind == ResultKind.SuccessWithWarnings
                ? _preparedMappings : null;
            _preparedMappings = null;
        }

        private static StepResult Fail(ApplyContext context, int entityIndex, string message)
        {
            context.Diagnostics.AddDiagnostic(new DiagnosticItem(DiagnosticCode.Other,
                $"A7 failed for saved entity {entityIndex}. {message}", "Review the restored entity binding.", DiagnosticTarget.ForSection("A7")));
            return StepResult.Failed(FailureKind.SyncFailed, StoredErrorCode.SyncFailed);
        }
    }
}
