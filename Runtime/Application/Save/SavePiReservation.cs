using System;
using ECSave.Application.Execution;
using ECSave.Application.Pipeline;
using ECSave.Application.Tracking;
using ECSave.Dod.Store;
using ECSave.Model;
using Unity.Collections;
using Unity.Jobs;
using Unity.Profiling;

namespace ECSave.Application.Save
{
    internal sealed class SavePiReservation : IStageRun<TrackingCoordinator>
    {
        internal const int MinimumCount = 16_384;
        internal static readonly ProfilerMarker Work = new ProfilerMarker("ECSave.Save.ReservePi");
        private readonly BufferScope _buffers;
        private readonly int _capacity;
        private readonly CancellationGate _gate;
        private NativeArray<PiStateRecord> _storage;

        private SavePiReservation(TrackingCoordinator tracking, StageServices services, int capacity)
        {
            Output = tracking;
            _buffers = services.Buffers;
            _gate = services.Gate;
            _capacity = capacity;
        }

        internal static SavePiReservation TryCreate(TrackingCoordinator tracking, StageServices services, SaveRuntimeSettings settings)
        {
            int count = tracking.PiState.Count;
            if (count < MinimumCount || (settings.FailOnCapacityExceeded && count > settings.CapacityLimit)) return null;
            int headroom = Math.Min(count / 64, 1024);
            return new SavePiReservation(tracking, services, count + Math.Min(headroom, int.MaxValue - count));
        }

        public TrackingCoordinator Output { get; }
        public JobHandle PendingJobs => default;
        public Action PendingWork => Reserve;

        public StageWait Poll()
        {
            _gate.ThrowIfCancellationRequested();
            return _storage.IsCreated ? StageWait.None : StageWait.Offload;
        }

        private void Reserve()
        {
            using var timing = Work.Auto();
            _storage = _buffers.AllocateArray<PiStateRecord>(_capacity, NativeArrayOptions.UninitializedMemory);
        }

        internal bool TryBorrow(int count, out NativeArray<PiStateRecord> states)
        {
            states = default;
            if (!_storage.IsCreated || count > _storage.Length) return false;
            states = _storage.GetSubArray(0, count);
            return true;
        }
    }
}
