using System;
using System.Threading;
#if ECSAVE_HAS_UNITASK && !ECSAVE_USE_AWAITABLE
using Cysharp.Threading.Tasks;
#else
using UnityEngine;
#endif

namespace ECSave
{
    internal enum WorkerCompletion { Default, ContinueLoad, ReleaseBuffers }

    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
    internal static class AsyncExecution
    {
#if ECSAVE_HAS_UNITASK && !ECSAVE_USE_AWAITABLE
        private readonly struct PreferredUpdate : System.Runtime.CompilerServices.ICriticalNotifyCompletion
        {
            private readonly PlayerLoopTiming _timing;

            internal PreferredUpdate(PlayerLoopTiming timing) => _timing = timing;
            public PreferredUpdate GetAwaiter() => this;
            public bool IsCompleted => false;
            public void GetResult() { }
            public void OnCompleted(Action continuation) => UnsafeOnCompleted(continuation);

            public void UnsafeOnCompleted(Action continuation)
            {
                try { PlayerLoopHelper.AddContinuation(_timing, continuation); }
                catch (InvalidOperationException) { PlayerLoopHelper.AddContinuation(PlayerLoopTiming.Update, continuation); }
            }
        }

        internal static bool IsMainThread => PlayerLoopHelper.IsMainThread;
        internal static async UniTask MainThreadAsync() => await UniTask.SwitchToMainThread();
        internal static async UniTask NextFrameAsync(CancellationToken cancellation = default)
        {
#if UNITY_EDITOR
            if (!UnityEngine.Application.isPlaying)
            {
                cancellation.ThrowIfCancellationRequested();
                await WaitForEditorUpdateAsync();
                cancellation.ThrowIfCancellationRequested();
                return;
            }
#endif
            await UniTask.NextFrame(cancellationToken: cancellation);
        }
        internal static async UniTask WaitForFrameAsync(bool waitForNextFrame, bool checkLate)
        {
            if (checkLate) await new PreferredUpdate(PlayerLoopTiming.LastPostLateUpdate);
            else if (waitForNextFrame) await UniTask.NextFrame(PlayerLoopTiming.Update);
            else await UniTask.Yield(PlayerLoopTiming.Update);
        }

#else
        internal static bool IsMainThread => Awaitable.MainThreadAsync().GetAwaiter().IsCompleted;
        internal static async Awaitable MainThreadAsync() => await Awaitable.MainThreadAsync();
        internal static Awaitable NextFrameAsync(CancellationToken cancellation = default) =>
            Awaitable.NextFrameAsync(cancellation);
        internal static Awaitable WaitForFrameAsync(bool waitForNextFrame, bool checkLate) => NextFrameAsync();

#endif

#if ENABLE_PROFILER
        [ThreadStatic] internal static Action<Action, long, long, long> WorkerTiming;
#if UNITY_EDITOR
        [ThreadStatic] internal static Action<string, long> AllocationSample;

        internal static Unity.Profiling.ProfilerRecorder StartAllocationCount() =>
            new Unity.Profiling.ProfilerRecorder("GC.Alloc", 1,
                Unity.Profiling.ProfilerRecorderOptions.StartImmediately |
                Unity.Profiling.ProfilerRecorderOptions.SumAllSamplesInFrame |
                Unity.Profiling.ProfilerRecorderOptions.CollectOnlyOnCurrentThread);

        internal static long FinishAllocationCount(Unity.Profiling.ProfilerRecorder recorder)
        {
            if (!recorder.Valid) return -1;
            recorder.Stop();
            long count = recorder.Count == 0 ? 0 : recorder.GetSample(0).Count;
            recorder.Dispose();
            return count;
        }
#endif
#endif

#if ECSAVE_HAS_UNITASK && !ECSAVE_USE_AWAITABLE
        internal static async UniTask RunOnWorkerAsync(Action work, WorkerCompletion completion = WorkerCompletion.Default)
#else
        internal static async Awaitable RunOnWorkerAsync(Action work, WorkerCompletion completion = WorkerCompletion.Default)
#endif
        {
#if ENABLE_PROFILER
            var record = WorkerTiming;
#if UNITY_EDITOR
            var allocation = AllocationSample;
#endif
            long requested = record == null ? 0 : System.Diagnostics.Stopwatch.GetTimestamp();
#endif
#if ECSAVE_HAS_UNITASK && !ECSAVE_USE_AWAITABLE
            var resumeTiming = UnityEngine.Application.isPlaying ? completion switch
            {
                WorkerCompletion.ContinueLoad => PlayerLoopTiming.EarlyUpdate,
                WorkerCompletion.ReleaseBuffers => PlayerLoopTiming.LastPostLateUpdate,
                _ => PlayerLoopTiming.Update
            } : PlayerLoopTiming.Update;
            await UniTask.SwitchToThreadPool();
#else
            await Awaitable.BackgroundThreadAsync();
#endif
#if ENABLE_PROFILER
            long started = record == null ? 0 : System.Diagnostics.Stopwatch.GetTimestamp();
#endif
#if UNITY_EDITOR && ENABLE_PROFILER
            var counter = allocation == null ? default : StartAllocationCount();
#endif
            try { work(); }
            finally
            {
#if ENABLE_PROFILER
#if UNITY_EDITOR
                long allocations = allocation == null ? 0 : FinishAllocationCount(counter);
#endif
                long finished = record == null ? 0 : System.Diagnostics.Stopwatch.GetTimestamp();
#endif
#if ECSAVE_HAS_UNITASK && !ECSAVE_USE_AWAITABLE
                if (resumeTiming != PlayerLoopTiming.Update) await new PreferredUpdate(resumeTiming);
                else await UniTask.SwitchToMainThread();
#else
                await Awaitable.MainThreadAsync();
#endif
#if ENABLE_PROFILER
#if UNITY_EDITOR
                allocation?.Invoke(work.Method.Name, allocations);
#endif
                record?.Invoke(work, started - requested, finished - started, System.Diagnostics.Stopwatch.GetTimestamp() - finished);
#endif
            }
        }

#if UNITY_EDITOR
#if ECSAVE_HAS_UNITASK && !ECSAVE_USE_AWAITABLE
        internal static UniTask WaitForEditorUpdateAsync()
#else
        internal static Awaitable WaitForEditorUpdateAsync()
#endif
        {
#if ECSAVE_HAS_UNITASK && !ECSAVE_USE_AWAITABLE
            var completion = new UniTaskCompletionSource();
            UnityEditor.EditorApplication.update += Resume;
            return completion.Task;
#else
            var completion = new AwaitableCompletionSource();
            UnityEditor.EditorApplication.update += Resume;
            return completion.Awaitable;
#endif

            void Resume()
            {
                UnityEditor.EditorApplication.update -= Resume;
                completion.TrySetResult();
            }
        }
#endif
    }
}
