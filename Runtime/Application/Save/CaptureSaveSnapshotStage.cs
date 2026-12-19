using System;
using System.Collections.Generic;
using ECSave.Application.Diagnostics;
using ECSave.Application.Execution;
using ECSave.Application.Pipeline;
using ECSave.Application.Registry;
using ECSave.Application.Tracking;
using ECSave.Codec;
using ECSave.Codec.Store;
using ECSave.Dod.Jobs;
using ECSave.Dod.Store;
using ECSave.EcsGateway.Managed;
using ECSave.EcsGateway.Unmanaged;
using ECSave.Registration;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Profiling;

using static ECSave.Application.Save.SnapshotSize;
using static ECSave.Application.Save.SnapshotAllocator;
namespace ECSave.Application.Save
{
    internal readonly struct CapturedSaveSnapshot
    {
        internal readonly SnapshotData Data;
        internal readonly NativeArray<PiStateRecord>.ReadOnly PiStates;
        internal readonly NativeArray<Entity>.ReadOnly SelectedEntities;
        internal readonly int EntityOrderVersion;
        internal readonly BufferScope FilterMatchScratch;

        internal CapturedSaveSnapshot(SnapshotData data, NativeArray<PiStateRecord>.ReadOnly piStates,
            NativeArray<Entity>.ReadOnly selectedEntities, int entityOrderVersion, BufferScope filterMatchScratch)
        {
            Data = data;
            PiStates = piStates;
            SelectedEntities = selectedEntities;
            EntityOrderVersion = entityOrderVersion;
            FilterMatchScratch = filterMatchScratch;
        }
    }

    internal sealed class CaptureSaveSnapshotStage : IStage<PiStateManager, CapturedSaveSnapshot>
    {
        internal static readonly ProfilerMarker Work = new ProfilerMarker("ECSave.Save.S2.Snapshot");
        internal static readonly ProfilerMarker WorldWaitWork = new ProfilerMarker("ECSave.Save.S2.WorldWait");
        internal static readonly ProfilerMarker PiAllocationWork = new ProfilerMarker("ECSave.Save.S2.PiAllocation");
        internal static readonly ProfilerMarker QueryPreparationWork = new ProfilerMarker("ECSave.Save.S2.QueryPreparation");
        internal static readonly ProfilerMarker CountSchedulingWork = new ProfilerMarker("ECSave.Save.S2.CountScheduling");
        internal static readonly ProfilerMarker CountWaitWork = new ProfilerMarker("ECSave.Save.S2.CountWait");
        internal static readonly ProfilerMarker AllocationWork = new ProfilerMarker("ECSave.Save.S2.Allocation");
        internal static readonly ProfilerMarker CaptureSchedulingWork = new ProfilerMarker("ECSave.Save.S2.CaptureScheduling");
        internal static readonly ProfilerMarker CaptureWaitWork = new ProfilerMarker("ECSave.Save.S2.CaptureWait");
        internal static readonly ProfilerMarker ExistsWaitWork = new ProfilerMarker("ECSave.Save.S2.ExistsWait");
        internal static readonly ProfilerMarker FinalizeWork = new ProfilerMarker("ECSave.Save.S2.Finalize");
        internal static readonly ProfilerMarker CleanupWork = new ProfilerMarker("ECSave.Save.S2.Cleanup");
        private readonly World _world;
        private readonly IReadOnlyList<EntityMatch> _selections;
        private readonly IReadOnlyList<IKernelScheduler> _schedulers;
        private readonly SavePiReservation _reservation;

        internal CaptureSaveSnapshotStage(World world, IReadOnlyList<EntityMatch> selections = null,
            IReadOnlyList<IKernelScheduler> schedulers = null, SavePiReservation reservation = null)
        {
            _world = world;
            _selections = selections ?? Array.Empty<EntityMatch>();
            _schedulers = schedulers ?? Array.Empty<IKernelScheduler>();
            _reservation = reservation;
        }

        public IStageRun<CapturedSaveSnapshot> Start(in PiStateManager input, StageServices services) =>
            new Run(this, input, services);

        private sealed class Run : IStageRun<CapturedSaveSnapshot>
        {
            private readonly CaptureSaveSnapshotStage _stage;
            private readonly PiStateManager _state;
            private readonly StageServices _services;
            private bool _complete;

            internal Run(CaptureSaveSnapshotStage stage, PiStateManager state, StageServices services)
            {
                _stage = stage;
                _state = state;
                _services = services;
            }

            public JobHandle PendingJobs => default;
            public Action PendingWork => null;
            public CapturedSaveSnapshot Output { get; private set; }

            public StageWait Poll()
            {
                if (!_complete)
                {
                    Output = _stage.Capture(_state, _services);
                    _complete = true;
                }
                return StageWait.None;
            }
        }

        private unsafe CapturedSaveSnapshot Capture(PiStateManager state, StageServices services)
        {
            using var timing = Work.Auto();
            var manager = EcsWorld.GetEntityManager(_world);
            using (WorldWaitWork.Auto()) EcsStructural.CompleteForSnapshot(manager);
            var accessSystem = EcsSnapshotAccessSystem.Get(_world);
            var entityHandle = EcsTypes.GetEntityTypeHandle(accessSystem);
            var registry = services.Registry;
            var buffers = services.Buffers;
            int piCount = state.Count;
            if (_reservation == null || !_reservation.TryBorrow(piCount, out var piStates))
            {
                using (PiAllocationWork.Auto())
                    piStates = buffers.AllocateArray<PiStateRecord>(piCount, NativeArrayOptions.UninitializedMemory);
            }
            int errorCount = 0;
            int dropped = 0;
            var errors = new ErrorBuffer { Count = &errorCount, DroppedCount = &dropped };
            var writer = new ErrorWriter(&errors);
            int existsErrorCount = 0;
            int existsDropped = 0;
            var existsErrors = new ErrorBuffer { Count = &existsErrorCount, DroppedCount = &existsDropped };
            var captures = new QueryCapture[registry.TypeCount];
            var filterCaptures = new QueryCapture[registry.TypeCount];
            var selectionCaptures = new QueryCapture[_selections.Count];
            JobHandle resolvingExists = default;
            EntityQuery? trackingQuery = null;
            var scratch = new BufferScope();
            try
            {
                using (QueryPreparationWork.Auto())
                {
                    var records = scratch.AllocateArray<ErrorRecord>(ErrorBuffer.Capacity, NativeArrayOptions.UninitializedMemory);
                    errors.Records = (ErrorRecord*)records.GetUnsafePtr();
                    for (int index = 0; index < captures.Length; index++)
                    {
                        var type = registry.Types[index];
                        if ((type.Kind == TypeKind.ChunkComponent && !(GetScheduler(index) is IChunkSnapshotCaptureScheduler)) ||
                            (type.Kind == TypeKind.SharedComponent && !(GetScheduler(index) is ISharedSnapshotValueResolver)))
                            throw new PipelineFailureException(StoredErrorCode.SnapshotInconsistent);
                        captures[index] = CreateCapture(manager, in registry, in type, true, scratch);
                        if ((type.Flags & TypeFlags.HasFilter) != 0)
                            filterCaptures[index] = CreateCapture(manager, in registry, in type, false, scratch);
                    }
                    for (int index = 0; index < _selections.Count; index++)
                    {
                        var selection = _selections[index];
                        if (RegisteredTypeQueries.TryCreateSelection(manager, in selection, out var query))
                            selectionCaptures[index] = OwnCapture(query, false, false, scratch);
                    }
                }

                JobHandle counting = default;
                try
                {
                    using var schedulingTiming = CountSchedulingWork.Auto();
                    if (piStates.Length != 0)
                    {
                        var existsRecords = scratch.AllocateArray<ErrorRecord>(ErrorBuffer.Capacity, NativeArrayOptions.UninitializedMemory);
                        existsErrors.Records = (ErrorRecord*)existsRecords.GetUnsafePtr();
                        var slots = state.ReadTrackingSlots();
                        var observations = scratch.AllocateArray<PiSlotObservation>(slots.Length);
                        var query = EcsQueries.CreateTrackingObservationQuery(manager);
                        trackingQuery = query;
                        resolvingExists = ChunkJob<ObserveTrackingSlotsJob>.ScheduleParallel(query, entityHandle, new ObserveTrackingSlotsJob
                        {
                            MarkerHandle = EcsTypes.GetTrackingMarkerHandle(manager),
                            AliveHandle = EcsTypes.GetAliveTrackingMarkerHandle(manager),
                            Slots = slots,
                            Observations = observations,
                        }, default);
                        var existsWriter = new ErrorWriter(&existsErrors);
                        if (state.TryScheduleDenseResolvedStateCopy(piStates, observations, existsWriter, resolvingExists, out var dense))
                            resolvingExists = dense;
                        else
                        {
                            resolvingExists = JobHandle.CombineDependencies(resolvingExists, state.ScheduleStateCopy(piStates));
                            resolvingExists = new ResolveExistsJob
                            {
                                States = piStates, Observations = observations, Errors = existsWriter,
                            }.Schedule(piStates.Length, 64, resolvingExists);
                        }
                    }
                    for (int index = 0; index < captures.Length; index++)
                    {
                        var type = registry.Types[index];
                        if (captures[index] is QueryCapture capture &&
                            !(type.Kind == TypeKind.Component && (type.Flags & TypeFlags.HasFilter) == 0 && capture.TryCountWholeChunks()))
                        {
                            var access = type.Kind == TypeKind.ChunkComponent
                                ? default : EcsTypes.GetTypeAccess(accessSystem, type.Kind, type.TypeIndex);
                            counting = JobHandle.CombineDependencies(counting, capture.ScheduleCount(entityHandle, access, writer));
                        }
                        if (filterCaptures[index] is QueryCapture filter)
                            counting = JobHandle.CombineDependencies(counting, filter.ScheduleCount(entityHandle, default, writer));
                    }
                    foreach (var selection in selectionCaptures)
                        if (selection != null)
                            counting = JobHandle.CombineDependencies(counting, selection.ScheduleCount(entityHandle, default, writer));
                }
                finally
                {
                    using (CountWaitWork.Auto()) counting.Complete();
                }
                if (errors.WrittenCount != 0) throw new PipelineFailureException((StoredErrorCode)errors.Records[0].Code);

                BufferScope filterMatchScratch;
                SnapshotData snapshot;
                int[] selectionCounts;
                NativeArray<Entity> selected;
                using (AllocationWork.Auto())
                {
                    filterMatchScratch = buffers.Own(new BufferScope());
                    snapshot = AllocateSnapshot(in registry, captures, filterCaptures, buffers, filterMatchScratch);
                    selectionCounts = new int[selectionCaptures.Length];
                    int selectedCount = 0;
                    for (int index = 0; index < selectionCaptures.Length; index++)
                    {
                        selectionCounts[index] = selectionCaptures[index]?.CountRows() ?? 0;
                        selectedCount = RequireInt((long)selectedCount + selectionCounts[index]);
                    }
                    selected = buffers.AllocateArray<Entity>(selectedCount, NativeArrayOptions.UninitializedMemory);
                }
                JobHandle capturing = default;
                try
                {
                    using var schedulingTiming = CaptureSchedulingWork.Auto();
                    for (int index = 0; index < captures.Length; index++)
                    {
                        var type = registry.Types[index];
                        var layout = snapshot.Types[index];
                        if (captures[index] is QueryCapture capture)
                        {
                            switch (type.Kind)
                            {
                                case TypeKind.SharedComponent:
                                    capturing = capture.ScheduleShared(accessSystem, entityHandle, in layout, in snapshot, writer, capturing);
                                    break;
                                case TypeKind.ChunkComponent:
                                    capturing = capture.ScheduleChunk(manager, (IChunkSnapshotCaptureScheduler)GetScheduler(index),
                                        in type, in layout, in snapshot, scratch, writer, capturing);
                                    break;
                                default:
                                    capturing = capture.ScheduleValues(accessSystem, entityHandle, in type, in layout, in snapshot,
                                        scratch, writer, capturing);
                                    break;
                            }
                        }
                        if (filterCaptures[index] is QueryCapture filter)
                            capturing = filter.ScheduleEntities(entityHandle, layout.FilterMatchEntityOffset,
                                layout.FilterMatchEntityCount, layout.TypeIndex, snapshot.FilterMatchEntities, writer, capturing);
                    }
                    int selectionOffset = 0;
                    for (int index = 0; index < selectionCaptures.Length; index++)
                    {
                        if (selectionCaptures[index] is QueryCapture selection)
                            capturing = selection.ScheduleEntities(entityHandle, selectionOffset, selectionCounts[index],
                                -1, selected, writer, capturing);
                        selectionOffset += selectionCounts[index];
                    }
                }
                finally
                {
                    using (CaptureWaitWork.Auto())
                    {
                        try { capturing.Complete(); }
                        finally
                        {
                            using (ExistsWaitWork.Auto()) resolvingExists.Complete();
                            resolvingExists = default;
                        }
                    }
                }
                using var finalizeTiming = FinalizeWork.Auto();
                CheckErrors(in existsErrors, piStates, services.Diagnostics);
                CheckErrors(in errors, piStates, services.Diagnostics);
                for (int index = 0; index < captures.Length; index++)
                {
                    if (!(captures[index] is QueryCapture capture)) continue;
                    var type = registry.Types[index];
                    var layout = snapshot.Types[index];
                    if (type.Kind == TypeKind.ChunkComponent)
                        capture.CheckChunkRanges(snapshot.ChunkGroupMemberRanges.GetSubArray(
                            layout.ChunkGroupMemberRangeOffset, layout.ChunkGroupCount));
                    else capture.CheckTotals();
                    if (type.Kind == TypeKind.SharedComponent)
                    {
                        ResolveSharedValues(manager, (ISharedSnapshotValueResolver)GetScheduler(index), in type, ref layout, in snapshot);
                        snapshot.Types[index] = layout;
                    }
                }
                foreach (var filter in filterCaptures) filter?.CheckTotals();
                foreach (var selection in selectionCaptures) selection?.CheckTotals();
                services.BaseSourceSave?.CompactDelta(ref snapshot, piStates.AsReadOnly());
                return new CapturedSaveSnapshot(snapshot, piStates.AsReadOnly(), selected.AsReadOnly(),
                    EcsStructural.GetEntityOrderVersion(manager), filterMatchScratch);
            }
            finally
            {
                using var cleanupTiming = CleanupWork.Auto();
                try { resolvingExists.Complete(); }
                finally
                {
                    try
                    {
                        if (trackingQuery is EntityQuery tracked) EcsQueries.Dispose(tracked);
                        foreach (var capture in captures) capture?.Dispose();
                        foreach (var filter in filterCaptures) filter?.Dispose();
                        foreach (var selection in selectionCaptures) selection?.Dispose();
                    }
                    finally { scratch.Dispose(); }
                }
            }
        }

        private IKernelScheduler GetScheduler(int index) => index < _schedulers.Count ? _schedulers[index] : null;

        private static void ResolveSharedValues(EntityManager manager, ISharedSnapshotValueResolver resolver,
            in TypeDescriptor type, ref TypeSnapshot layout, in SnapshotData snapshot)
        {
            using var ids = new NativeParallelHashMap<int, int>(layout.SharedValueCount, Allocator.Temp);
            var indices = snapshot.SharedIndices.GetSubArray(layout.SharedIndexOffset, layout.SharedValueCount);
            var rows = snapshot.SharedValueIds.GetSubArray(layout.SharedValueIdOffset, layout.EntityCount);
            int valueCount = 0;
            for (int row = 0; row < rows.Length; row++)
            {
                int index = rows[row];
                if (!ids.TryGetValue(index, out int id))
                {
                    if (valueCount == indices.Length) throw new PipelineFailureException(StoredErrorCode.SnapshotInconsistent);
                    id = valueCount++;
                    ids.TryAdd(index, id);
                    indices[id] = index;
                }
                rows[row] = id;
            }
            if (valueCount != 0)
            {
                var args = new SharedSnapshotValueArgs(manager, indices.GetSubArray(0, valueCount), snapshot.Values,
                    layout.ValueByteOffset, type.RuntimeSize);
                resolver.Resolve(in args);
            }
            layout.SharedValueCount = valueCount;
            layout.ValueCount = valueCount;
            layout.ValueByteLength = valueCount * type.RuntimeSize;
        }

        private static QueryCapture CreateCapture(EntityManager manager, in CompiledRegistryView registry,
            in TypeDescriptor type, bool requireType, BufferScope scratch)
        {
            if (!RegisteredTypeQueries.TryCreate(manager, in registry, in type, requireType, out var query, out var presenceCheck))
                return null;
            return OwnCapture(query, requireType && type.Kind == TypeKind.Buffer, presenceCheck.HasValue, scratch);
        }

        private static QueryCapture OwnCapture(EntityQuery query, bool isBuffer, bool checkPresence, BufferScope scratch)
        {
            try
            {
                int chunks = EcsQueries.CountUnfilteredChunks(query);
                if (chunks != 0) return new QueryCapture(query, chunks, isBuffer, checkPresence, scratch);
            }
            catch
            {
                EcsQueries.Dispose(query);
                throw;
            }
            EcsQueries.Dispose(query);
            return null;
        }

        private static unsafe void CheckErrors(in ErrorBuffer errors, NativeArray<PiStateRecord> piStates, IDiagnosticsSink diagnostics)
        {
            if (errors.WrittenCount == 0) return;
            bool missingNotification = false;
            for (int i = 0; i < errors.WrittenCount; i++)
            {
                var error = errors.Records[i];
                if ((StoredErrorCode)error.Code != StoredErrorCode.MissingNotification) continue;
                missingNotification = true;
                var id = piStates[(int)error.ItemIndex].Id;
                diagnostics.AddDiagnostic(new DiagnosticItem(DiagnosticCode.MissingNotificationPersistentId,
                    "The tracked entity disappeared without a matching destruction notification.",
                    "Review the order of entity destruction and tracking updates.", DiagnosticTarget.ForPersistentId(new PersistentId(id))));
            }
            throw new PipelineFailureException(missingNotification ? StoredErrorCode.MissingNotification : (StoredErrorCode)errors.Records[0].Code);
        }
    }
}
