using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using ECSave.Application.Tracking;
using ECSave.Dod.Store;
using ECSave.EcsGateway.Managed;
using Unity.Collections;

namespace ECSave.Application.Apply
{
    internal readonly struct ProviderPiReplacement
    {
        internal readonly StoredPersistentId Incoming;
        internal readonly PiStateRecord Previous;

        internal ProviderPiReplacement(StoredPersistentId incoming, PiStateRecord previous)
        {
            Incoming = incoming;
            Previous = previous;
        }
    }

    /// <summary>Executes the provider-specific part of A5 after L4 and L6 have prepared it.</summary>
    internal sealed class ReplaceProviderPiStep : IApplyStep
    {
        private readonly PiStateManager _state;
        private readonly IReadOnlyList<ProviderPiReplacement> _replacements;
        private NativeArray<PiStateUndoRecord> _undo;
        private readonly LoadTrackingProjection _tracking;
        private int _started;

        internal ReplaceProviderPiStep(PiStateManager state, IReadOnlyList<ProviderPiReplacement> replacements,
            NativeArray<PiStateUndoRecord> undo, LoadTrackingProjection tracking)
        {
            _state = state;
            _replacements = replacements;
            _undo = undo;
            _tracking = tracking;
        }

        internal StepResult ValidateBeforeApply(ApplyContext context)
        {
            foreach (var replacement in _replacements)
            {
                var previous = replacement.Previous;
                if (!ApplyPiStateAndTrackingMarkersStep.MatchesLiveMarker(context.Manager, previous.Entity, in previous))
                    return ApplyPiStateAndTrackingMarkersStep.InvalidBinding(context, previous.Id);
                if (_state.TryGet(replacement.Incoming, out var current) && current.Exists &&
                    (_tracking?.MatchesObservedDestruction(in current) != true ||
                    EcsStructural.HasAliveMarker(context.Manager, current.Entity)))
                    return ApplyPiStateAndTrackingMarkersStep.InvalidBinding(context, replacement.Incoming);
            }
            return StepResult.Success;
        }

        public StepResult Apply(ApplyContext context)
        {
            foreach (var replacement in _replacements)
            {
                var previous = replacement.Previous;
                if (!_state.IsTracked(previous.Entity, previous.Slot, previous.Generation) ||
                    !EcsStructural.TryGetLiveTrackingMarker(context.Manager, previous.Entity, out var marker) ||
                    marker.Slot != previous.Slot || marker.Generation != previous.Generation)
                    throw new InvalidOperationException("The PI binding changed after L4 validation.");
                _state.TryGet(replacement.Incoming, out var original);
                int offset = _started++ * 2;
                if (original.Exists)
                {
                    if (_tracking?.MatchesObservedDestruction(in original) != true ||
                        !_state.TryMarkDestroyed(original.Entity, original.Slot, original.Generation))
                        throw new InvalidOperationException("The incoming PI already has a live binding.");
                    _undo[offset] = new PiStateUndoRecord { Id = replacement.Incoming, Original = original };
                }
                if (!_state.TryRegister(replacement.Incoming, previous.Entity,
                    (previous.Flags & PiFlags.CollectOnDestroy) != 0, out var current))
                    throw new InvalidOperationException("The incoming PI could not be registered.");
                _undo[offset] = new PiStateUndoRecord { Id = current.Id, Original = original };
                if (!_state.TryRelease(in previous)) throw new InvalidOperationException("The previous PI could not be released.");
                _undo[offset + 1] = new PiStateUndoRecord { Id = previous.Id, Original = previous };
                EcsStructural.SetTrackingMarker(context.Manager, in context.Section, previous.Entity, current.Slot, current.Generation);
            }
            return StepResult.Success;
        }

        public void Undo(ApplyContext context)
        {
            Exception failure = null;
            for (int i = _started - 1; i >= 0; i--)
            {
                for (int j = 1; j >= 0; j--)
                {
                    var undo = _undo[i * 2 + j];
                    if (!undo.Id.IsValid) continue;
                    try
                    {
                        if (!_state.RestoreAfterLoad(in undo.Id, in undo.Original))
                            throw new InvalidOperationException("The original PI could not be restored.");
                    }
                    catch (Exception error) { failure ??= error; }
                }
                var previous = _replacements[i].Previous;
                try { EcsStructural.SetTrackingMarker(context.Manager, in context.Section, previous.Entity, previous.Slot, previous.Generation); }
                catch (Exception error) { failure ??= error; }
            }
            if (failure != null) ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }
}
