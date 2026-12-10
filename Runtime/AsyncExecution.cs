using System;
using System.Threading;
#if ECSAVE_HAS_UNITASK && !ECSAVE_USE_AWAITABLE
using Cysharp.Threading.Tasks;
#else
using UnityEngine;
#endif

namespace ECSave
{
    internal static class AsyncExecution
    {
#if ECSAVE_HAS_UNITASK && !ECSAVE_USE_AWAITABLE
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
        internal static async UniTask WaitForFrameAsync(bool waitForNextFrame)
        {
            if (waitForNextFrame) await UniTask.NextFrame(PlayerLoopTiming.Update);
            else await UniTask.Yield(PlayerLoopTiming.Update);
        }

        internal static async UniTask RunOnWorkerAsync(Action work)
        {
            await UniTask.SwitchToThreadPool();
            try { work(); }
            finally { await UniTask.SwitchToMainThread(); }
        }
#else
        internal static bool IsMainThread => Awaitable.MainThreadAsync().GetAwaiter().IsCompleted;
        internal static async Awaitable MainThreadAsync() => await Awaitable.MainThreadAsync();
        internal static Awaitable NextFrameAsync(CancellationToken cancellation = default) =>
            Awaitable.NextFrameAsync(cancellation);
        internal static Awaitable WaitForFrameAsync(bool waitForNextFrame) => NextFrameAsync();

        internal static async Awaitable RunOnWorkerAsync(Action work)
        {
            await Awaitable.BackgroundThreadAsync();
            try { work(); }
            finally { await Awaitable.MainThreadAsync(); }
        }
#endif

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