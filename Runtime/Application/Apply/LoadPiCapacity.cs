using System;
using ECSave.Application.Diagnostics;
using ECSave.Application.Execution;
using ECSave.Application.Tracking;
using ECSave.Dod.Store;
using Unity.Collections;
using Unity.Profiling;

namespace ECSave.Application.Apply
{
    internal struct PiStateUndoRecord
    {
        public StoredPersistentId Id;
        public PiStateRecord Original;
    }

    /// <summary>Prepares the L6 reservation for the already validated A5 changes.</summary>
    internal static class LoadPiCapacity
    {
        internal static readonly ProfilerMarker ReservationWork = new ProfilerMarker("ECSave.Load.L6.PiReservation");
        internal static readonly ProfilerMarker UndoAllocationWork = new ProfilerMarker("ECSave.Load.L6.PiUndoAllocation");

        internal static StepResult Prepare(PiStateManager state, int insertions, int updates, int releases,
            int warnAt, int limit, BufferScope buffers, IDiagnosticsSink diagnostics,
            out NativeArray<PiStateUndoRecord> undoRecords, NativeArray<PiStateUndoRecord> preparedUndo = default)
        {
            undoRecords = default;
            int current = state.Count;
            if (insertions < 0 || updates < 0 || releases < 0 || releases > current)
                throw new ArgumentException("The PI mutation counts are invalid.");

            long peak = (long)current + insertions;
            long projected = peak - releases;
            long undoCount = (long)insertions + updates + releases;
            if (preparedUndo.IsCreated && preparedUndo.Length != undoCount)
                throw new ArgumentException("The undo allocation does not match the PI plan.", nameof(preparedUndo));
            try
            {
                bool reserved;
                using (ReservationWork.Auto())
                    reserved = undoCount <= int.MaxValue && state.TryReserveForLoad(insertions, releases);
                if (!reserved)
                    return CannotReserve(diagnostics, peak, undoCount);
                if (preparedUndo.IsCreated) undoRecords = preparedUndo;
                else
                    using (UndoAllocationWork.Auto())
                        undoRecords = buffers.AllocateArray<PiStateUndoRecord>((int)undoCount);
            }
            catch (OutOfMemoryException)
            {
                return CannotReserve(diagnostics, peak, undoCount);
            }

            if (projected >= limit || projected >= warnAt)
            {
                bool atLimit = projected >= limit;
                int threshold = atLimit ? limit : warnAt;
                diagnostics.AddWarning(new WarningItem(atLimit ? WarningCode.CapacityLimitReached : WarningCode.CapacityThresholdReached,
                    WarningSeverity.RecommendedFix, $"PI count is {current}. The projected count is {projected} and the configured threshold is {threshold}.",
                    "PI state", "Review the retained PI count and configured thresholds."));
            }
            return StepResult.Success;
        }

        private static StepResult CannotReserve(IDiagnosticsSink diagnostics, long peak, long undoCount)
        {
            diagnostics.AddDiagnostic(new DiagnosticItem(DiagnosticCode.Other,
                $"L6 could not reserve storage for {peak} PI entries and {undoCount} undo records.",
                "Review the available memory and PI counts.", DiagnosticTarget.ForSection("L6")));
            return StepResult.Failed(FailureKind.SyncFailed, StoredErrorCode.SyncFailed);
        }
    }
}
