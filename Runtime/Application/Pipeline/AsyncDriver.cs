#if ECSAVE_HAS_UNITASK && !ECSAVE_USE_AWAITABLE
using Cysharp.Threading.Tasks;
#endif
using System;
using System.Diagnostics;
using UnityEngine;
using ECSave;
using Unity.Profiling;

namespace ECSave.Application.Pipeline
{
    internal enum PipelineSchedule { Default, LoadWithWorkerRelease }

    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
    internal static class AsyncDriver
    {
        private static readonly long FrameBudgetTicks = Stopwatch.Frequency / 1000;
        [ThreadStatic] internal static long FrameDeadlineTicks;
        internal static readonly ProfilerMarker MainThreadWork = new ProfilerMarker("ECSave.AsyncPipeline.MainThread");
        internal static readonly ProfilerMarker CompleteJobsWork = new ProfilerMarker("ECSave.AsyncPipeline.CompleteJobs");

        internal static bool ShouldYieldForFrameDeadline() =>
            FrameDeadlineTicks != 0 && Stopwatch.GetTimestamp() >= FrameDeadlineTicks;

#if ENABLE_PROFILER
        [ThreadStatic] internal static Action<StageWait, long> YieldTiming;
#endif

        internal static void DriveToCompletion<TIn, TOut>(IStage<TIn, TOut> pipeline, TIn input,
            StageServices services, Action<TOut> onCompleted, Action<Exception> onFailed, PipelineSchedule schedule = PipelineSchedule.Default) =>
            Observe(NotifyCompletion(Drive(pipeline, input, services, schedule), onCompleted, onFailed));

        internal static void CompleteAfterOffload(Action work, Action completion, PipelineSchedule schedule) =>
            Observe(FinishAfterOffload(work, completion, schedule));

#if ECSAVE_HAS_UNITASK && !ECSAVE_USE_AWAITABLE
        private static async UniTask FinishAfterOffload(Action work, Action completion, PipelineSchedule schedule)
#else
        private static async Awaitable FinishAfterOffload(Action work, Action completion, PipelineSchedule schedule)
#endif
        {
            var timing = schedule == PipelineSchedule.LoadWithWorkerRelease
                ? WorkerCompletion.ReleaseBuffers : WorkerCompletion.Default;
            try { await AsyncExecution.RunOnWorkerAsync(work, timing); }
            finally { completion(); }
        }

#if ECSAVE_HAS_UNITASK && !ECSAVE_USE_AWAITABLE
        private static void Observe(UniTask operation)
#else
        private static void Observe(Awaitable operation)
#endif
        {
            var awaiter = operation.GetAwaiter();
            if (awaiter.IsCompleted) Finish();
            else awaiter.OnCompleted(Finish);

            void Finish()
            {
                try { awaiter.GetResult(); }
                catch (Exception error) { UnityEngine.Debug.LogException(error); }
            }
        }

#if ECSAVE_HAS_UNITASK && !ECSAVE_USE_AWAITABLE
        private static async UniTask NotifyCompletion<TOut>(UniTask<TOut> operation,
#else
        private static async Awaitable NotifyCompletion<TOut>(Awaitable<TOut> operation,
#endif
            Action<TOut> onCompleted, Action<Exception> onFailed)
        {
            TOut result;
            try { result = await operation; }
            catch (Exception failure)
            {
                onFailed(failure);
                return;
            }
            onCompleted(result);
        }

#if ECSAVE_HAS_UNITASK && !ECSAVE_USE_AWAITABLE
        public static async UniTask<TOut> Drive<TIn, TOut>(IStage<TIn, TOut> pipeline, TIn input, StageServices services, PipelineSchedule schedule = PipelineSchedule.Default)
#else
        public static async Awaitable<TOut> Drive<TIn, TOut>(IStage<TIn, TOut> pipeline, TIn input, StageServices services, PipelineSchedule schedule = PipelineSchedule.Default)
#endif
        {
            if (pipeline == null) throw new ArgumentNullException(nameof(pipeline));
            if (services == null) throw new ArgumentNullException(nameof(services));

            bool workerLoad = schedule == PipelineSchedule.LoadWithWorkerRelease;
            long frameStart = Stopwatch.GetTimestamp();
            IStageRun<TOut> run;
            using (MainThreadWork.Auto())
                run = pipeline.Start(input, services);
            if (run == null) throw new InvalidOperationException("A pipeline stage returned a null run.");

            while (true)
            {
                StageWait wait;
                using (MainThreadWork.Auto())
                {
                    services.Gate.ThrowIfCancellationRequested();
                    FrameDeadlineTicks = frameStart + FrameBudgetTicks;
                    try
                    {
#if UNITY_EDITOR && ENABLE_PROFILER
                        var allocation = AsyncExecution.AllocationSample;
                        if (allocation != null)
                        {
                            var counter = AsyncExecution.StartAllocationCount();
                            try { wait = run.Poll(); }
                            finally { allocation("MainPoll", AsyncExecution.FinishAllocationCount(counter)); }
                        }
                        else
#endif
                            wait = run.Poll();
                    }
                    finally { FrameDeadlineTicks = 0; }
                }
                bool overBudget = wait != StageWait.NextFrame && Stopwatch.GetTimestamp() - frameStart >= FrameBudgetTicks;
                bool dispatchBeforeYield = overBudget && wait == StageWait.Offload && UnityEngine.Application.isPlaying;
                if (overBudget && !dispatchBeforeYield)
                {
                    if (wait == StageWait.None && workerLoad && services.Buffers.HasBuffers && services.Buffers.CanDisposeOnWorker)
                        return run.Output;
                    await YieldExecution(StageWait.None);
                    frameStart = Stopwatch.GetTimestamp();
                }
                switch (wait)
                {
                    case StageWait.None:
                        return run.Output;
                    case StageWait.Jobs:
                    {
                        var handle = run.PendingJobs;
                        long usedTicks = 0;
                        if (workerLoad && !handle.IsCompleted)
                        {
                            int frame = Time.frameCount;
                            long elapsed = Stopwatch.GetTimestamp() - frameStart;
                            await YieldExecution(StageWait.Jobs, checkLate: true);
                            if (Time.frameCount == frame) usedTicks = elapsed;
                        }
                        while (!handle.IsCompleted)
                        {
                            await YieldExecution(StageWait.Jobs);
                            usedTicks = 0;
                        }
                        using (MainThreadWork.Auto())
                        using (CompleteJobsWork.Auto())
                            handle.Complete();
                        frameStart = Stopwatch.GetTimestamp() - usedTicks;
                        break;
                    }
                    case StageWait.Offload:
                    {
                        Action work = run.PendingWork;
                        if (work == null) throw new InvalidOperationException("An Offload wait requires pending work.");
                        int dispatchFrame = dispatchBeforeYield ? Time.frameCount : 0;
                        try { await AsyncExecution.RunOnWorkerAsync(work, workerLoad ? WorkerCompletion.ContinueLoad : WorkerCompletion.Default); }
                        finally
                        {
                            if (dispatchBeforeYield && Time.frameCount == dispatchFrame)
                                await YieldExecution(StageWait.NextFrame);
                        }
                        frameStart = Stopwatch.GetTimestamp();
                        break;
                    }
                    case StageWait.BaseState:
                    {
                        StoredErrorCode? error;
                        var waiter = services.BaseStateWaiter ?? throw new InvalidOperationException(
                            "Base State waiting was requested while Base Source is disabled.");
                        try { error = await waiter.WaitAsync(services.Gate.Token); }
                        finally { await AsyncExecution.MainThreadAsync(); }
                        services.Gate.ThrowIfCancellationRequested();
                        if (error.HasValue) throw new PipelineFailureException(error.Value);
                        frameStart = Stopwatch.GetTimestamp();
                        break;
                    }
                    case StageWait.NextFrame:
                        await YieldExecution(StageWait.NextFrame);
                        frameStart = Stopwatch.GetTimestamp();
                        break;
                    default:
                        throw new InvalidOperationException("A pipeline stage returned an unknown wait state.");
                }
            }
        }

#if ECSAVE_HAS_UNITASK && !ECSAVE_USE_AWAITABLE
        private static async UniTask YieldExecution(StageWait reason, bool checkLate = false)
#else
        private static async Awaitable YieldExecution(StageWait reason, bool checkLate = false)
#endif
        {
#if UNITY_EDITOR
            if (!UnityEngine.Application.isPlaying)
            {
                await AsyncExecution.WaitForEditorUpdateAsync();
                return;
            }
#endif
#if ENABLE_PROFILER
            var record = YieldTiming;
            long start = record == null ? 0 : Stopwatch.GetTimestamp();
#endif
            await AsyncExecution.WaitForFrameAsync(reason != StageWait.None, checkLate);
#if ENABLE_PROFILER
            record?.Invoke(reason, Stopwatch.GetTimestamp() - start);
#endif
        }

    }
}
