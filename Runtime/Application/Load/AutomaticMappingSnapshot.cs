using ECSave.Application.Diagnostics;
using ECSave.Application.Execution;
using ECSave.Application.Pipeline;
using ECSave.Application.Tracking;
using ECSave.Dod.Jobs;
using ECSave.Dod.Store;
using ECSave.Dod.Validation;
using ECSave.EcsGateway.Managed;
using ECSave.EcsGateway.Unmanaged;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using Unity.Jobs;
using Unity.Profiling;

namespace ECSave.Application.Load
{
    [BurstCompile]
    internal sealed class AutomaticMappingSnapshot
    {
        internal static readonly ProfilerMarker QueryWork = new ProfilerMarker("ECSave.Load.Mapping.Query");
        internal static readonly ProfilerMarker ScheduleWork = new ProfilerMarker("ECSave.Load.Mapping.Schedule");
        internal static readonly ProfilerMarker WaitWork = new ProfilerMarker("ECSave.Load.Mapping.Wait");
        internal static readonly ProfilerMarker ChunkWork = new ProfilerMarker("ECSave.Load.Mapping.Chunk");
        internal static readonly ProfilerMarker BatchWork = new ProfilerMarker("ECSave.Load.Mapping.CheckBatch");

        internal static readonly ProfilerMarker ReleaseWork = new ProfilerMarker("ECSave.Load.Mapping.Release");
        private readonly BufferScope _scratch;
        internal bool HasObservations => !_scratch.IsDisposed;
        internal bool IsDiscarded => _buffers.IsDisposed;
        private readonly NativeArray<SavedEntityRecord>.ReadOnly _saved;
        private readonly NativeParallelHashMap<StoredPersistentId, int> _rows;
        private readonly NativeArray<PiStateRecord> _originalByRow;
        private readonly bool _captureBySlot;
        private readonly NativeArray<PiStateRecord> _observed;
        private readonly NativeArray<BindingObservation> _status;
        private readonly LoadStartSnapshot _start;
        private readonly BufferScope _buffers;
        private readonly NativeArray<byte> _completeBatches;
        private readonly MappingTable _denseMapping;
        private EntityQuery? _ownedCaptureQuery;
        private JobHandle _pendingCapture;
        private MappingSlotLookup _pendingSlots;
        private bool _waitingVerify;
        private bool _captured;

        internal AutomaticMappingSnapshot(NativeArray<SavedEntityRecord>.ReadOnly saved, LoadStartSnapshot start, BufferScope buffers)
        {
            _saved = saved;
            _start = start;
            _buffers = buffers.Own(new BufferScope());
            _scratch = _buffers.Own(new BufferScope());
            _status = _scratch.AllocateArray<BindingObservation>(saved.Length);
            var originals = _buffers.Own(new BufferScope());
            _originalByRow = originals.AllocateArray<PiStateRecord>(saved.Length, NativeArrayOptions.UninitializedMemory);
            _observed = _scratch.AllocateArray<PiStateRecord>(saved.Length);
            _captureBySlot = TryIndexDenseSlots(start.AutoBindings, _originalByRow, _observed);
            _rows = _scratch.OwnNative(new NativeParallelHashMap<StoredPersistentId, int>(_captureBySlot ? 0 : saved.Length, Allocator.Persistent));
            if (!_captureBySlot)
            {
                originals.Dispose();
                _originalByRow = default;
                for (int i = 0; i < saved.Length; i++)
                {
                    var id = saved[i].Id;
                    if (id.IsValid && !_rows.TryAdd(id, i))
                        throw new PipelineFailureException(StoredErrorCode.PiDuplicate);
                }
            }
        }

        internal static AutomaticMappingSnapshot PrepareDenseCandidate(NativeArray<SavedEntityRecord>.ReadOnly saved,
            LoadStartSnapshot start, BufferScope buffers)
        {
            if (saved.Length == 0 || saved.Length != start.AutoBindings.Slots.Length ||
                start.Tracking?.HasObservedDestruction == true || start.AutoBindings.CompleteIndex(saved.Length) == null)
                return null;
            return new AutomaticMappingSnapshot(saved, start, buffers, start.AutoBindings.Slots);
        }

        private AutomaticMappingSnapshot(NativeArray<SavedEntityRecord>.ReadOnly saved, LoadStartSnapshot start,
            BufferScope buffers, PiSlotSnapshot slots)
        {
            _saved = saved;
            _start = start;
            _captureBySlot = true;
            _buffers = buffers.Own(new BufferScope());
            _scratch = _buffers.Own(new BufferScope());
            _status = _scratch.AllocateArray<BindingObservation>(saved.Length);
            _observed = _scratch.AllocateArray<PiStateRecord>(saved.Length, NativeArrayOptions.UninitializedMemory);
            _rows = _scratch.OwnNative(new NativeParallelHashMap<StoredPersistentId, int>(0, Allocator.Persistent));
            _originalByRow = _buffers.AllocateArray<PiStateRecord>(saved.Length, NativeArrayOptions.UninitializedMemory);
            int batches = 1 + (slots.Length - 1) / IndexDenseBindingsJob.RowsPerBatch;
            _completeBatches = _scratch.AllocateArray<byte>(batches);
            _denseMapping = new MappingTable
            {
                RuntimeEntityOf = _buffers.AllocateArray<Entity>(saved.Length, NativeArrayOptions.UninitializedMemory),
                State = _buffers.AllocateArray<MappingState>(saved.Length, NativeArrayOptions.UninitializedMemory),
                CoversEntireRegion = saved.Length == start.Region.Length,
                OriginalByRow = _originalByRow
            };
        }

        internal JobHandle ScheduleIndex(NativeArray<StoredErrorCode> error, JobHandle dependency)
        {
            var index = new IndexDenseBindingsJob
            {
                Saved = _saved, Error = error, Observed = _observed, OriginalByRow = _originalByRow,
                Region = _start.RegionIndex(), Targets = _denseMapping.RuntimeEntityOf,
                States = _denseMapping.State, Complete = _completeBatches
            };
            _start.AutoBindings.Slots.SetIndexSource(ref index);
            return index.Schedule(_completeBatches.Length, 1, dependency);
        }

        private bool TryIndexDenseSlots(AutoPiBindings bindings, NativeArray<PiStateRecord> originalByRow,
            NativeArray<PiStateRecord> observed)
        {
            for (int i = 0; i < _saved.Length; i++)
            {
                var id = _saved[i].Id;
                if (id.Kind != StoredPersistentIdKind.AutoAssigned || !bindings.TryGetOriginal(id, out var original)) return false;
                int slot = original.Slot;
                if ((uint)slot >= (uint)_saved.Length) return false;
                if (observed[slot].Id.IsValid) throw new PipelineFailureException(StoredErrorCode.PiDuplicate);
                // An unobserved slot retains its expected ID, with Exists clear.
                observed[slot] = new PiStateRecord(id, default, slot, 0, 0);
                originalByRow[i] = original;
            }
            return true;
        }

        internal void Capture(EntityManager manager, PiStateManager state)
        {
            if (!BeginCapture(manager, state, out var pending)) return;
            while (true)
            {
                using (WaitWork.Auto()) pending.Complete();
                if (!CompleteCapture(out pending)) break;
            }
        }

        internal bool BeginCapture(EntityManager manager, PiStateManager state, out JobHandle pending)
        {
            pending = default;
            _waitingVerify = false;
            EntityQuery query;
            if (_start.TrackedMappingTargets is EntityQuery cached) query = cached;
            else
            {
                using (QueryWork.Auto()) query = EcsQueries.CreateTrackedLoadMappingTargets(manager);
                _ownedCaptureQuery = query;
            }
            try
            {
                _pendingSlots = state.ReadMappingSlots();
                pending = ScheduleTrackedBindings(manager, _pendingSlots, query);
                if (!pending.IsCompleted)
                {
                    JobHandle.ScheduleBatchedJobs();
                    _pendingCapture = pending;
                    return true;
                }
                _pendingCapture = pending;
                return CompleteCapture(out pending);
            }
            catch
            {
                DisposeOwnedQuery();
                throw;
            }
        }

        internal unsafe bool CompleteCapture(out JobHandle pending)
        {
            pending = default;
            try
            {
                using (WaitWork.Auto()) _pendingCapture.Complete();
                _pendingCapture = default;
            }
            finally
            {
                DisposeOwnedQuery();
            }

            if (_waitingVerify)
            {
                _waitingVerify = false;
                _captured = true;
                return false;
            }
            if (!_completeBatches.IsCreated)
            {
                _captured = true;
                return false;
            }

            bool allVerified;
            using (BatchWork.Auto())
                allVerified = AllVerified((BindingObservation*)_status.GetUnsafeReadOnlyPtr(), _status.Length);
            if (allVerified)
            {
                _captured = true;
                return false;
            }

            var resolve = new VerifyDenseBindingsJob
            {
                BatchWork = BatchWork, Observed = _observed,
                Slots = _pendingSlots, Status = _status, Complete = _completeBatches
            };
            using (ScheduleWork.Auto()) pending = resolve.Schedule(_completeBatches.Length, 1);
            if (!pending.IsCompleted)
            {
                JobHandle.ScheduleBatchedJobs();
                _pendingCapture = pending;
                _waitingVerify = true;
                return true;
            }
            using (WaitWork.Auto()) pending.Complete();
            _captured = true;
            return false;
        }

        private void DisposeOwnedQuery()
        {
            if (!_ownedCaptureQuery.HasValue) return;
            using (QueryWork.Auto()) EcsQueries.Dispose(_ownedCaptureQuery.Value);
            _ownedCaptureQuery = default;
        }

        [BurstCompile]
        internal static unsafe bool AllVerified(BindingObservation* status, int count)
        {
            int mismatches = 0;
            for (int i = 0; i < count; i++)
                mismatches |= (int)status[i] ^ (int)BindingObservation.Verified;
            return mismatches == 0;
        }

        private JobHandle ScheduleTrackedBindings(EntityManager manager, MappingSlotLookup slots, EntityQuery query)
        {
            var capture = new CaptureLoadBindingsJob
            {
                ChunkWork = ChunkWork,
                CaptureBySlot = _captureBySlot,
                VerifyOriginal = _completeBatches.IsCreated,
                Markers = EcsTypes.GetTrackingMarkerHandle(manager),
                SavedRows = _rows, Slots = slots, Observed = _observed, Status = _status
            };
            var check = new CheckUnobservedBindingsJob
            {
                BatchWork = BatchWork,
                CaptureBySlot = _captureBySlot,
                Saved = _saved, Observed = _observed, Slots = slots, Status = _status
            };
            JobHandle captureHandle;
            using (ScheduleWork.Auto())
                captureHandle = ChunkJob<CaptureLoadBindingsJob>.ScheduleParallel(query, EcsTypes.GetEntityTypeHandle(manager), capture, default);
            if (_completeBatches.IsCreated) return captureHandle;

            try
            {
                using (ScheduleWork.Auto()) return check.ScheduleBatch(_saved.Length, 256, captureHandle);
            }
            catch
            {
                using (WaitWork.Auto()) captureHandle.Complete();
                throw;
            }
        }

        internal void Discard()
        {
            using (ReleaseWork.Auto()) _buffers.Dispose();
        }

        private void ReleaseObservations()
        {
            using (ReleaseWork.Auto()) _scratch.Dispose();
        }

        internal bool FinishIndex()
        {
            if (AllBatchesMatched()) return true;
            Discard();
            return false;
        }

        private bool AllBatchesMatched()
        {
            if (!HasObservations || !_completeBatches.IsCreated) return false;
            for (int i = 0; i < _completeBatches.Length; i++)
                if (_completeBatches[i] == 0) return false;
            return true;
        }

        internal bool TryGetCompleteMapping(out MappingTable mapping)
        {
            mapping = default;
            if (!_captured || !AllBatchesMatched()) return false;
            ReleaseObservations();
            mapping = _denseMapping;
            return true;
        }

        private int ObservationIndex(int row) => _captureBySlot ? _originalByRow[row].Slot : row;

        private PiStateRecord CapturedBinding(int row, int index) =>
            _status[index] == BindingObservation.Verified ? _originalByRow[row] : _observed[index];

        internal bool TryResolve(IDiagnosticsSink diagnostics, out MappingTable mapping)
        {
            mapping = default;
            if (!_captured || !HasObservations) return false;
            try
            {
                for (int i = 0; i < _saved.Length; i++)
                {
                    int index = ObservationIndex(i);
                    if (_status[index] == BindingObservation.Review) return false;
                    var current = CapturedBinding(i, index);
                    if (!current.Exists) continue;
                    if (_captureBySlot && current.Id != _saved[i].Id) return false;
                    if (_start.Tracking?.MatchesObservedDestruction(in current) == true) return false;
                    if (current.Id.Kind == StoredPersistentIdKind.AutoAssigned &&
                        !(_captureBySlot ? new OriginalBinding(_originalByRow[i]).Matches(current) : _start.MatchesAutoBinding(in current)))
                    {
                        LoadMappingValidation.ChangedAutomaticBinding(diagnostics, current.Id);
                        throw new PipelineFailureException(StoredErrorCode.MappingInvalid);
                    }
                }
                var targets = _denseMapping.RuntimeEntityOf;
                var states = _denseMapping.State;
                if (!targets.IsCreated)
                {
                    targets = _buffers.AllocateArray<Entity>(_saved.Length, NativeArrayOptions.UninitializedMemory);
                    states = _buffers.AllocateArray<MappingState>(_saved.Length, NativeArrayOptions.UninitializedMemory);
                }
                int inside = 0;
                for (int i = 0; i < _saved.Length; i++)
                {
                    var current = CapturedBinding(i, ObservationIndex(i));
                    if (!current.Exists)
                    {
                        targets[i] = Entity.Null;
                        states[i] = MappingState.None;
                        continue;
                    }
                    targets[i] = current.Entity;
                    states[i] = _start.Contains(current.Entity) ? MappingState.Mapped : MappingState.OutOfRegion;
                    if (states[i] == MappingState.Mapped) inside++;
                    else LoadMappingValidation.WarnOutsideRegion(diagnostics, current.Entity, current.Id);
                }
                // A tracked entity has one marker and each saved PI has one row.
                mapping = new MappingTable
                {
                    RuntimeEntityOf = targets, State = states, CoversEntireRegion = inside == _start.Region.Length,
                    OriginalByRow = _originalByRow
                };
                return true;
            }
            finally
            {
                if (mapping.State.IsCreated) ReleaseObservations();
                else Discard();
            }
        }
    }
}
