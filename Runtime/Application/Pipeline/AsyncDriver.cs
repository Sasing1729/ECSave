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
    internal static class AsyncDriver
    {
        private static readonly long FrameBudgetTicks = Stopwatch.Frequency / 1000;
        internal static readonly ProfilerMarker MainThreadWork = new ProfilerMarker("ECSave.AsyncPipeline.MainThread");

        internal static void DriveToCompletion<TIn, TOut>(IStage<TIn, TOut> pipeline, TIn input,
            StageServices services, Action<TOut> onCompleted, Action<Exception> onFailed) =>
            Observe(NotifyCompletion(Drive(pipeline, input, services), onCompleted, onFailed));

        internal static void CompleteAfterOffload(Action work, Action completion) => Observe(FinishAfterOffload(work, completion));

#if ECSAVE_HAS_UNITASK && !ECSAVE_USE_AWAITABLE
        private static async UniTask FinishAfterOffload(Action work, Action completion)
#else
        private static async Awaitable FinishAfterOffload(Action work, Action completion)
#endif
        {
            try { await AsyncExecution.RunOnWorkerAsync(work); }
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
        public static async UniTask<TOut> Drive<TIn, TOut>(IStage<TIn, TOut> pipeline, TIn input, StageServices services)
#else
        public static async Awaitable<TOut> Drive<TIn, TOut>(IStage<TIn, TOut> pipeline, TIn input, StageServices services)
#endif
        {
            if (pipeline == null) throw new ArgumentNullException(nameof(pipeline));
            if (services == null) throw new ArgumentNullException(nameof(services));

            IStageRun<TOut> run;
            using (MainThreadWork.Auto())
                run = pipeline.Start(input, services);
            if (run == null) throw new InvalidOperationException("A pipeline stage returned a null run.");
            long frameStart = Stopwatch.GetTimestamp();

            while (true)
            {
                StageWait wait;
                using (MainThreadWork.Auto())
                {
                    services.Gate.ThrowIfCancellationRequested();
                    wait = run.Poll();
                }
                if (wait != StageWait.NextFrame && Stopwatch.GetTimestamp() - frameStart >= FrameBudgetTicks)
                {
                    await YieldExecution(waitForNextFrame: false);
                    frameStart = Stopwatch.GetTimestamp();
                }
                switch (wait)
                {
                    case StageWait.None:
                        return run.Output;
                    case StageWait.Jobs:
                    {
                        var handle = run.PendingJobs;
                        while (!handle.IsCompleted) await YieldExecution(waitForNextFrame: true);
                        using (MainThreadWork.Auto())
                            handle.Complete();
                        frameStart = Stopwatch.GetTimestamp();
                        break;
                    }
                    case StageWait.Offload:
                    {
                        Action work = run.PendingWork;
                        if (work == null) throw new InvalidOperationException("An Offload wait requires pending work.");
                        await AsyncExecution.RunOnWorkerAsync(work);
                        frameStart = Stopwatch.GetTimestamp();
                        break;
                    }
                    case StageWait.BaseState:
                    {
                        StoredErrorCode? error;
                        try { error = await services.BaseStateWaiter.WaitAsync(services.Gate.Token); }
                        finally { await AsyncExecution.MainThreadAsync(); }
                        services.Gate.ThrowIfCancellationRequested();
                        if (error.HasValue) throw new PipelineFailureException(error.Value);
                        frameStart = Stopwatch.GetTimestamp();
                        break;
                    }
                    case StageWait.NextFrame:
                        await YieldExecution(waitForNextFrame: true);
                        frameStart = Stopwatch.GetTimestamp();
                        break;
                    default:
                        throw new InvalidOperationException("A pipeline stage returned an unknown wait state.");
                }
            }
        }

#if ECSAVE_HAS_UNITASK && !ECSAVE_USE_AWAITABLE
        private static async UniTask YieldExecution(bool waitForNextFrame)
#else
        private static async Awaitable YieldExecution(bool waitForNextFrame)
#endif
        {
#if UNITY_EDITOR
            if (!UnityEngine.Application.isPlaying)
            {
                await AsyncExecution.WaitForEditorUpdateAsync();
                return;
            }
#endif
            await AsyncExecution.WaitForFrameAsync(waitForNextFrame);

        }

    }
}
