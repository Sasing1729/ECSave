using ECSave.Codec.Store;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;

namespace ECSave.Dod.Store
{
    internal readonly struct SnapshotCapturePublication
    {
        [ReadOnly] private readonly NativeReference<SnapshotPublicationResult> _result;

        internal SnapshotCapturePublication(NativeReference<SnapshotPublicationResult> result) => _result = result;

        internal SnapshotPublicationResult GetResult() => _result.IsCreated ? _result.Value : default;

        internal NativeArray<T>.ReadOnly ReadRows<T>(NativeList<T> capturedRows) where T : unmanaged =>
            GetResult().Status == SnapshotPublicationStatus.Succeeded ? capturedRows.AsArray().AsReadOnly() : default;

        internal static JobHandle Schedule(NativeReference<SnapshotPublicationResult> result, NativeArray<int> errorCounters,
            NativeArray<ErrorRecord> errors, JobHandle dependency) =>
            new PublishCaptureResult { Result = result, ErrorCounters = errorCounters, Errors = errors }.Schedule(dependency);

        [BurstCompile]
        private struct PublishCaptureResult : IJob
        {
            [ReadOnly] public NativeArray<int> ErrorCounters;
            [ReadOnly] public NativeArray<ErrorRecord> Errors;
            public NativeReference<SnapshotPublicationResult> Result;

            public void Execute()
            {
                int count = ErrorCounters[0];
                if (count == 0)
                {
                    Result.Value = new SnapshotPublicationResult(SnapshotPublicationStatus.Succeeded);
                    return;
                }

                var error = Errors.Length != 0 ? (StoredErrorCode)Errors[0].Code : default;
                if (error == default) error = StoredErrorCode.SnapshotInconsistent;
                Result.Value = new SnapshotPublicationResult(SnapshotPublicationStatus.Failed, error);
            }
        }
    }
}
