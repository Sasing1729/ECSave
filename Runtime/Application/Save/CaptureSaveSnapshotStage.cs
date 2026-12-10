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

        internal CaptureSaveSnapshotStage(World world, IReadOnlyList<EntityMatch> selections = null,
            IReadOnlyList<IKernelScheduler> schedulers = null)
        {
            _world = world;
            _selections = selections ?? Array.Empty<EntityMatch>();
            _schedulers = schedulers ?? Array.Empty<IKernelScheduler>();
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
            NativeArray<PiStateRecord> piStates;
            using (PiAllocationWork.Auto())
                piStates = buffers.AllocateArray<PiStateRecord>(state.Count, NativeArrayOptions.UninitializedMemory);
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
                if (services.BaseSourceSave.IsEnabled)
                {
                    var input = new SaveDeltaInput { Snapshot = snapshot, PiStates = piStates.AsReadOnly() };
                    services.BaseSourceSave.ScheduleDelta(in input, default, out var delta).Complete();
                    snapshot = delta.Snapshot;
                }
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

        private static SnapshotData AllocateSnapshot(in CompiledRegistryView registry, QueryCapture[] captures,
            QueryCapture[] filterCaptures, BufferScope buffers, BufferScope filterMatchScratch)
        {
            var layouts = buffers.AllocateArray<TypeSnapshot>(registry.TypeCount);
            int entityCount = 0, valueBytes = 0, rangeCount = 0, enableBytes = 0, filterCount = 0;
            int sharedRowCount = 0, sharedIndexCount = 0, chunkGroupCount = 0, chunkMemberCount = 0;
            for (int index = 0; index < layouts.Length; index++)
            {
                var type = registry.Types[index];
                var capture = captures[index];
                int rows = capture?.CountRows() ?? 0;
                int elementCount = type.Kind == TypeKind.Buffer ? capture?.CountElements() ?? 0 : rows;
                bool grouped = type.Kind == TypeKind.SharedComponent || type.Kind == TypeKind.ChunkComponent;
                if (grouped) elementCount = capture?.CountOccupiedChunks() ?? 0;
                int alignment = elementCount != 0 && type.RuntimeSize != 0
                    ? EcsTypes.GetSnapshotValueAlignment(type.TypeIndex) : 1;
                if (!SnapshotValueRange.TryReserve(ref valueBytes, elementCount, type.RuntimeSize, alignment,
                    out int valueOffset, out int bytes))
                    throw new PipelineFailureException(StoredErrorCode.LimitExceeded);
                int bits = (type.Flags & TypeFlags.Enableable) != 0 ? RequireInt((rows + 7L) / 8) : 0;
                int matched = filterCaptures[index]?.CountRows() ?? 0;
                var layout = new TypeSnapshot
                {
                    TypeIndex = type.TypeIndex, Kind = type.Kind,
                    EntityOffset = entityCount, EntityCount = rows,
                    EnableBitsOffset = enableBytes, EnableBitsLength = bits,
                    FilterMatchEntityOffset = filterCount, FilterMatchEntityCount = matched,
                };
                if (type.Kind == TypeKind.Buffer)
                {
                    layout.BufferRangeOffset = rangeCount;
                    layout.BufferElementByteOffset = valueOffset;
                    layout.BufferElementByteLength = bytes;
                    rangeCount = RequireInt((long)rangeCount + rows);
                }
                else
                {
                    layout.ValueByteOffset = valueOffset;
                    layout.ValueByteLength = bytes;
                    layout.ValueCount = elementCount;
                }
                if (type.Kind == TypeKind.SharedComponent)
                {
                    layout.SharedValueIdOffset = sharedRowCount;
                    layout.SharedIndexOffset = sharedIndexCount;
                    layout.SharedValueCount = elementCount;
                    sharedRowCount = RequireInt((long)sharedRowCount + rows);
                    sharedIndexCount = RequireInt((long)sharedIndexCount + elementCount);
                }
                if (type.Kind == TypeKind.ChunkComponent)
                {
                    layout.EntityCount = 0;
                    layout.ChunkGroupMemberRangeOffset = chunkGroupCount;
                    layout.ChunkGroupCount = elementCount;
                    layout.ChunkEntityOffset = chunkMemberCount;
                    layout.ChunkEntityCount = rows;
                    chunkGroupCount = RequireInt((long)chunkGroupCount + elementCount);
                    chunkMemberCount = RequireInt((long)chunkMemberCount + rows);
                }
                layouts[index] = layout;
                entityCount = RequireInt((long)entityCount + layout.EntityCount);
                enableBytes = RequireInt((long)enableBytes + bits);
                filterCount = RequireInt((long)filterCount + matched);
            }
            return new SnapshotData
            {
                Types = layouts, TypeCount = layouts.Length,
                Entities = buffers.AllocateArray<Entity>(entityCount, NativeArrayOptions.UninitializedMemory),
                Values = buffers.AllocateArray<byte>(valueBytes, NativeArrayOptions.UninitializedMemory),
                EnableBits = buffers.AllocateArray<byte>(enableBytes, NativeArrayOptions.UninitializedMemory),
                BufferRanges = buffers.AllocateArray<int2>(rangeCount, NativeArrayOptions.UninitializedMemory),
                SharedValueIds = buffers.AllocateArray<int>(sharedRowCount, NativeArrayOptions.UninitializedMemory),
                SharedIndices = buffers.AllocateArray<int>(sharedIndexCount, NativeArrayOptions.UninitializedMemory),
                ChunkGroupMemberRanges = buffers.AllocateArray<int2>(chunkGroupCount),
                ChunkEntities = buffers.AllocateArray<Entity>(chunkMemberCount, NativeArrayOptions.UninitializedMemory),
                FilterMatchEntities = filterMatchScratch.AllocateArray<Entity>(filterCount, NativeArrayOptions.UninitializedMemory),
            };
        }

        private static int RequireInt(long count)
        {
            if (count < 0 || count > int.MaxValue) throw new PipelineFailureException(StoredErrorCode.LimitExceeded);
            return (int)count;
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

        private sealed class QueryCapture : IDisposable
        {
            private readonly EntityQuery _query;
            private readonly bool _isBuffer;
            private readonly bool _checkPresence;
            private CaptureScratch _scratch;

            internal QueryCapture(EntityQuery query, int chunks, bool isBuffer, bool checkPresence, BufferScope buffers)
            {
                _query = query;
                _isBuffer = isBuffer;
                _checkPresence = checkPresence;
                int elementChunks = isBuffer ? chunks : 0;
                _scratch = new CaptureScratch
                {
                    ChunkCounts = buffers.AllocateArray<int>(chunks),
                    ChunkOffsets = buffers.AllocateArray<int>(chunks),
                    ChunkElementCounts = buffers.AllocateArray<int>(elementChunks),
                    ChunkElementOffsets = buffers.AllocateArray<int>(elementChunks),
                    CapturedChunkCounts = buffers.AllocateArray<int>(chunks),
                    CapturedChunkElementCounts = buffers.AllocateArray<int>(elementChunks),
                };
            }

            internal JobHandle ScheduleCount(EntityTypeHandle entityType, TypeAccess access, ErrorWriter errors) =>
                ChunkJob<CountChunkJob>.ScheduleParallel(_query, entityType, new CountChunkJob
                {
                    Counts = _scratch.ChunkCounts, BufferElementCounts = _scratch.ChunkElementCounts,
                    IsBuffer = _isBuffer, CheckTargetPresence = _checkPresence, Access = access, Errors = errors,
                }, default);

            internal bool TryCountWholeChunks() => !_checkPresence && EcsQueries.TryCopyWholeChunkCounts(_query, _scratch.ChunkCounts);

            internal int CountRows() => WriteOffsets(_scratch.ChunkCounts, _scratch.ChunkOffsets);
            internal int CountElements() => WriteOffsets(_scratch.ChunkElementCounts, _scratch.ChunkElementOffsets);
            internal int CountOccupiedChunks()
            {
                int count = 0;
                foreach (int rows in _scratch.ChunkCounts)
                    if (rows != 0) count++;
                return count;
            }

            internal JobHandle ScheduleShared(SystemBase system, EntityTypeHandle entityType, in TypeSnapshot layout,
                in SnapshotData snapshot, ErrorWriter errors, JobHandle dependency) =>
                ChunkJob<CaptureSharedSnapshotJob>.ScheduleParallel(_query, entityType, new CaptureSharedSnapshotJob
                {
                    RowCounts = _scratch.ChunkCounts, RowOffsets = _scratch.ChunkOffsets, CapturedCounts = _scratch.CapturedChunkCounts,
                    Entities = snapshot.Entities.GetSubArray(layout.EntityOffset, layout.EntityCount),
                    RowSharedIndices = snapshot.SharedValueIds.GetSubArray(layout.SharedValueIdOffset, layout.EntityCount),
                    Access = EcsTypes.GetTypeAccess(system, TypeKind.SharedComponent, layout.TypeIndex), Errors = errors,
                }, dependency);

            internal JobHandle ScheduleChunk(EntityManager manager, IChunkSnapshotCaptureScheduler scheduler,
                in TypeDescriptor type, in TypeSnapshot layout, in SnapshotData snapshot, BufferScope scratch,
                ErrorWriter errors, JobHandle dependency)
            {
                var groupIndices = scratch.AllocateArray<int>(_scratch.ChunkCounts.Length, NativeArrayOptions.UninitializedMemory);
                int group = 0;
                for (int index = 0; index < groupIndices.Length; index++)
                    groupIndices[index] = _scratch.ChunkCounts[index] != 0 ? group++ : -1;
                var args = new ChunkSnapshotCaptureArgs(manager, _query, _scratch.ChunkCounts, _scratch.ChunkOffsets, groupIndices,
                    snapshot.ChunkEntities.GetSubArray(layout.ChunkEntityOffset, layout.ChunkEntityCount),
                    snapshot.ChunkGroupMemberRanges.GetSubArray(layout.ChunkGroupMemberRangeOffset, layout.ChunkGroupCount),
                    snapshot.Values.GetSubArray(layout.ValueByteOffset, layout.ValueByteLength), type.RuntimeSize, errors);
                return scheduler.ScheduleCapture(in args, dependency);
            }

            internal void CheckChunkRanges(NativeArray<int2> captured)
            {
                int group = 0;
                for (int chunk = 0; chunk < _scratch.ChunkCounts.Length; chunk++)
                {
                    int rows = _scratch.ChunkCounts[chunk];
                    if (rows == 0) continue;
                    var range = captured[group++];
                    if (range.x != _scratch.ChunkOffsets[chunk] || range.y != rows)
                        throw new PipelineFailureException(StoredErrorCode.SnapshotInconsistent);
                }
            }

            internal JobHandle ScheduleValues(SystemBase system, EntityTypeHandle entityType, in TypeDescriptor type,
                in TypeSnapshot layout, in SnapshotData snapshot, BufferScope scratch, ErrorWriter errors, JobHandle dependency)
            {
                bool enableable = (type.Flags & TypeFlags.Enableable) != 0;
                _scratch.EnableStates = scratch.AllocateArray<byte>(enableable ? layout.EntityCount : 0);
                var values = new CaptureSectionJob
                {
                    PlannedChunkCounts = _scratch.ChunkCounts, ChunkOffsets = _scratch.ChunkOffsets,
                    PlannedChunkElementCounts = _scratch.ChunkElementCounts, ChunkElementOffsets = _scratch.ChunkElementOffsets,
                    CapturedChunkCounts = _scratch.CapturedChunkCounts, CapturedChunkElementCounts = _scratch.CapturedChunkElementCounts,
                    EntityOutput = snapshot.Entities, ValueOutput = snapshot.Values, BufferRangeOutput = snapshot.BufferRanges,
                    EnableStateOutput = _scratch.EnableStates, Access = EcsTypes.GetTypeAccess(system, type.Kind, type.TypeIndex),
                    Kind = type.Kind, TypeIndex = type.TypeIndex, RuntimeSize = type.RuntimeSize,
                    EntityOffset = layout.EntityOffset, EntityCount = layout.EntityCount,
                    ValueByteOffset = layout.ValueByteOffset, ValueByteLength = layout.ValueByteLength,
                    BufferRangeOffset = layout.BufferRangeOffset, BufferElementByteOffset = layout.BufferElementByteOffset,
                    BufferElementByteLength = layout.BufferElementByteLength, IsEnableable = enableable,
                    CheckTargetPresence = _checkPresence, Errors = errors,
                };
                var captured = ChunkJob<CaptureSectionJob>.ScheduleParallel(_query, entityType, values, dependency);
                if (layout.EnableBitsLength == 0) return captured;
                try
                {
                    return new PackEnableBitsJob
                    {
                        RowStates = _scratch.EnableStates, PackedBits = snapshot.EnableBits,
                        RowCount = layout.EntityCount, PackedByteOffset = layout.EnableBitsOffset, Errors = errors,
                    }.Schedule(layout.EnableBitsLength, 64, captured);
                }
                catch
                {
                    captured.Complete();
                    throw;
                }
            }

            internal JobHandle ScheduleEntities(EntityTypeHandle entityType, int offset, int count, int typeIndex,
                NativeArray<Entity> output, ErrorWriter errors, JobHandle dependency) =>
                ChunkJob<CaptureFilterEntitiesJob>.ScheduleParallel(_query, entityType, new CaptureFilterEntitiesJob
                {
                    PlannedChunkCounts = _scratch.ChunkCounts, ChunkOffsets = _scratch.ChunkOffsets,
                    CapturedChunkCounts = _scratch.CapturedChunkCounts, EntityOutput = output,
                    OutputOffset = offset, OutputCount = count, TypeIndex = typeIndex, Errors = errors,
                }, dependency);

            internal void CheckTotals()
            {
                CheckTotals(_scratch.ChunkCounts, _scratch.CapturedChunkCounts);
                CheckTotals(_scratch.ChunkElementCounts, _scratch.CapturedChunkElementCounts);
            }

            private static int WriteOffsets(NativeArray<int> counts, NativeArray<int> offsets)
            {
                int length = 0;
                for (int i = 0; i < counts.Length; i++)
                {
                    offsets[i] = length;
                    length = RequireInt((long)length + counts[i]);
                }
                return length;
            }

            private static void CheckTotals(NativeArray<int> planned, NativeArray<int> captured)
            {
                for (int i = 0; i < planned.Length; i++)
                    if (planned[i] != captured[i]) throw new PipelineFailureException(StoredErrorCode.SnapshotInconsistent);
            }

            public void Dispose() => EcsQueries.Dispose(_query);
        }
    }
}
