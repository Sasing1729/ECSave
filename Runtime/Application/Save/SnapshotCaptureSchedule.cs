using System;
using ECSave.Codec.Store;
using ECSave.Dod.Store;
using Unity.Collections;
using Unity.Jobs;
using UnityEngine;

namespace ECSave.Application.Save
{
    internal sealed class SnapshotCaptureSchedule
    {
        internal delegate void ScheduleJobs(ref JobHandle dependency);

        private readonly NativeReference<SnapshotPublicationResult> _result;
        private bool _reserved;

        internal SnapshotCaptureSchedule(NativeReference<SnapshotPublicationResult> result) => _result = result;

        internal SnapshotCapturePublication Publication => new SnapshotCapturePublication(_result);

        internal JobHandle Schedule(JobHandle dependency, NativeArray<int> errorCounters, NativeArray<ErrorRecord> errors,
            ScheduleJobs scheduleJobs)
        {
            if (!AsyncExecution.IsMainThread)
                throw new InvalidOperationException("Schedule the snapshot capture on the Unity main thread.");
            if (_reserved)
                throw new InvalidOperationException("This snapshot handle has already reserved a capture. Create a new handle to capture again.");
            if (scheduleJobs == null) throw new ArgumentNullException(nameof(scheduleJobs));

            _reserved = true;
            try
            {
                scheduleJobs(ref dependency);
                return SnapshotCapturePublication.Schedule(_result, errorCounters, errors, dependency);
            }
            catch
            {
                dependency.Complete();
                var result = _result;
                result.Value = new SnapshotPublicationResult(SnapshotPublicationStatus.Failed, StoredErrorCode.SnapshotInconsistent);
                throw;
            }
        }
    }
}
