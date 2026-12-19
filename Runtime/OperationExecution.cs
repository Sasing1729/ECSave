#if ECSAVE_HAS_UNITASK && !ECSAVE_USE_AWAITABLE
using Cysharp.Threading.Tasks;
#endif
using System;
using System.Threading;
using ECSave.Application.BaseSource;
using ECSave.Application.Diagnostics;
using ECSave.Application.Execution;
using ECSave.Application.Pipeline;
using Unity.Profiling;
using UnityEngine;

namespace ECSave
{
    internal sealed class OperationExecution : IDisposable
    {
        internal static readonly ProfilerMarker AsyncLifecycleWork = new ProfilerMarker("ECSave.AsyncOperation.Lifecycle");
        internal static readonly ProfilerMarker ResultLogWork = new ProfilerMarker("ECSave.Operation.ResultLog");
        internal static readonly ProfilerMarker BufferReleaseWork = new ProfilerMarker("ECSave.Operation.BufferRelease");
        internal static readonly ProfilerMarker WorldReleaseWork = new ProfilerMarker("ECSave.Operation.WorldRelease");

        private readonly SaveSystemLifetime.OperationLease _lease;
        private readonly OperationResultLog _resultLog;

        internal StageServices Services { get; }

        private OperationExecution(SaveSystemLifetime.OperationLease lease, StageServices services, OperationResultLog resultLog)
        {
            _lease = lease;
            Services = services;
            _resultLog = resultLog;
        }

        internal static FailureKind? TryBeginSerialize(SaveSystemLifetime lifetime, ExecutionOptions options,
            out OperationExecution execution, CancellationToken cancellation = default) =>
            TryBegin(lifetime, options, out execution, cancellation, serialize: true, provider: null);

        internal static FailureKind? TryBeginDeserialize(SaveSystemLifetime lifetime, ExecutionOptions options,
            out OperationExecution execution, CancellationToken cancellation = default, IBaseSourceStreamingProvider provider = null) =>
            TryBegin(lifetime, options, out execution, cancellation, serialize: false, provider: provider);

        private static FailureKind? TryBegin(SaveSystemLifetime lifetime, ExecutionOptions options,
            out OperationExecution execution, CancellationToken cancellation, bool serialize, IBaseSourceStreamingProvider provider)
        {
            execution = null;
            var failure = lifetime.TryBeginOperation(out var lease);
            if (failure.HasValue) return failure;

            BufferScope buffers = null;
            try
            {
                buffers = new BufferScope();
                var recorder = lifetime.BaseState;
                var save = serialize && recorder != null
                    ? new SaveBaseSourceContributor(recorder, lifetime.Registry, lifetime.Tracking, lifetime.BaseSourceSettings, buffers)
                    : null;
                var load = !serialize && recorder != null
                    ? new BaseSourceResolver(recorder, lifetime.BaseSourceSettings, lifetime.Registry, lifetime.Tracking,
                        provider, lifetime.SetWaitingForBaseState)
                    : null;
                var services = new StageServices(lifetime.Registry.View, options, buffers, new DiagnosticsCollector(),
                    new CancellationGate(cancellation), load, save);
                execution = new OperationExecution(lease, services, lifetime.ResultLog);
                return null;
            }
            catch
            {
                buffers?.Dispose();
                lease.Dispose();
                throw;
            }
        }

        internal SerializeResult Run<TInput>(IStage<TInput, SerializeResult> stage, TInput input,
            Func<Exception, StageServices, SerializeResult> resolveFailure) => Run(stage, input, resolveFailure, _resultLog.Write);

        internal LoadResult Run<TInput>(IStage<TInput, LoadResult> stage, TInput input,
            Func<Exception, StageServices, LoadResult> resolveFailure) => Run(stage, input, resolveFailure, _resultLog.Write);

        private TResult Run<TInput, TResult>(IStage<TInput, TResult> stage, TInput input,
            Func<Exception, StageServices, TResult> resolveFailure, Action<TResult> writeLog)
        {
            try
            {
                TResult result = Drive(stage, input, resolveFailure);
                writeLog(result);
                return result;
            }
            finally { Dispose(); }
        }

        private TResult Drive<TInput, TResult>(IStage<TInput, TResult> stage, TInput input,
            Func<Exception, StageServices, TResult> resolveFailure)
        {
            try { return SyncDriver.Drive(stage, input, Services); }
            catch (Exception exception) { return resolveFailure(exception, Services); }
        }

#if ECSAVE_HAS_UNITASK && !ECSAVE_USE_AWAITABLE
        internal UniTask<SerializeResult> RunAsync<TInput>(IStage<TInput, SerializeResult> stage, TInput input,
#else
        internal Awaitable<SerializeResult> RunAsync<TInput>(IStage<TInput, SerializeResult> stage, TInput input,
#endif
            Func<Exception, StageServices, SerializeResult> resolveFailure) => RunAsync(stage, input, resolveFailure, _resultLog.Write);

#if ECSAVE_HAS_UNITASK && !ECSAVE_USE_AWAITABLE
        internal UniTask<LoadResult> RunAsync<TInput>(IStage<TInput, LoadResult> stage, TInput input,
#else
        internal Awaitable<LoadResult> RunAsync<TInput>(IStage<TInput, LoadResult> stage, TInput input,
#endif
            Func<Exception, StageServices, LoadResult> resolveFailure)
        {
            Action<LoadResult, Action<LoadResult>> finalize = Services.BaseStateWaiter is BaseSourceResolver resolver
                ? resolver.FinalizeLoad : null;
            return RunAsync(stage, input, resolveFailure, _resultLog.Write, offloadBufferRelease: true, finalize: finalize);
        }

#if ECSAVE_HAS_UNITASK && !ECSAVE_USE_AWAITABLE
        private UniTask<TResult> RunAsync<TInput, TResult>(IStage<TInput, TResult> stage, TInput input,
#else
        private Awaitable<TResult> RunAsync<TInput, TResult>(IStage<TInput, TResult> stage, TInput input,
#endif
            Func<Exception, StageServices, TResult> resolveFailure, Action<TResult> writeLog, bool offloadBufferRelease = false,
            Action<TResult, Action<TResult>> finalize = null)
        {
#if ECSAVE_HAS_UNITASK && !ECSAVE_USE_AWAITABLE
            UniTaskCompletionSource<TResult> completion;
            UniTask<TResult> awaitable;
            using (AsyncLifecycleWork.Auto())
            {
                completion = new UniTaskCompletionSource<TResult>();
                awaitable = completion.Task;
            }
#else
            AwaitableCompletionSource<TResult> completion;
            Awaitable<TResult> awaitable;
            using (AsyncLifecycleWork.Auto())
            {
                completion = new AwaitableCompletionSource<TResult>();
                awaitable = completion.Awaitable;
            }
#endif
            bool releaseOnWorker = offloadBufferRelease && UnityEngine.Application.isPlaying;
            var schedule = releaseOnWorker && finalize == null
                ? PipelineSchedule.LoadWithWorkerRelease : PipelineSchedule.Default;
            AsyncDriver.DriveToCompletion(stage, input, Services, Complete, Fail, schedule);
            return awaitable;

            void Complete(TResult result)
            {
                if (finalize == null) PublishResult(result);
                else finalize(result, PublishResult);
            }

            void PublishResult(TResult result)
            {
                using (AsyncLifecycleWork.Auto())
                    using (ResultLogWork.Auto()) writeLog(result);
                ReleaseAndPublish(() => completion.TrySetResult(result));
            }

            void Fail(Exception exception)
            {
                TResult result;
                try { result = resolveFailure(exception, Services); }
                catch (Exception unexpected)
                {
                    ReleaseAndPublish(() => completion.TrySetException(unexpected));
                    return;
                }
                Complete(result);
            }

            void ReleaseAndPublish(Action publish)
            {
                using (AsyncLifecycleWork.Auto())
                {
                    if (releaseOnWorker && Services.Buffers.HasBuffers && Services.Buffers.CanDisposeOnWorker)
                    {
                        AsyncDriver.CompleteAfterOffload(ReleaseBuffers, Finish, schedule);
                        return;
                    }

                    Dispose();
                }
                publish();

                void Finish()
                {
                    using (AsyncLifecycleWork.Auto()) ReleaseWorld();
                    publish();
                }
            }
        }

        public void Dispose()
        {
            try { ReleaseBuffers(); }
            finally { ReleaseWorld(); }
        }

        private void ReleaseBuffers()
        {
            using (BufferReleaseWork.Auto()) Services.Buffers.Dispose();
        }

        private void ReleaseWorld()
        {
            using (WorldReleaseWork.Auto()) _lease.Dispose();
        }
    }
}
