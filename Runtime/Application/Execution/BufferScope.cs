using System;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;

namespace ECSave.Application.Execution
{
    /// <summary>Owns per-operation disposable buffers and releases them together.</summary>
    internal sealed class BufferScope : IDisposable
    {
        private readonly struct OwnedBuffer
        {
            internal readonly IDisposable Value;
            internal readonly bool WorkerSafe;

            internal OwnedBuffer(IDisposable value, bool workerSafe)
            {
                Value = value;
                WorkerSafe = workerSafe;
            }
        }

        private List<OwnedBuffer> _buffers;

        public BufferScope()
        {
            _buffers = new List<OwnedBuffer>();
        }

        public bool IsDisposed => _buffers == null;

        internal bool HasBuffers => _buffers != null && _buffers.Count != 0;

        internal bool CanDisposeOnWorker
        {
            get
            {
                if (_buffers == null) return true;
                foreach (var entry in _buffers)
                    if (!entry.WorkerSafe && !(entry.Value is BufferScope child && child.CanDisposeOnWorker)) return false;
                return true;
            }
        }

        public T Own<T>(T buffer) where T : IDisposable => Add(buffer, workerSafe: false);

        internal NativeArray<T> OwnNative<T>(NativeArray<T> buffer) where T : struct => Add(buffer, workerSafe: true);
        internal NativeParallelHashSet<T> OwnNative<T>(NativeParallelHashSet<T> buffer) where T : unmanaged, IEquatable<T> =>
            Add(buffer, workerSafe: true);
        internal NativeParallelHashMap<TKey, TValue> OwnNative<TKey, TValue>(NativeParallelHashMap<TKey, TValue> buffer)
            where TKey : unmanaged, IEquatable<TKey> where TValue : unmanaged => Add(buffer, workerSafe: true);
        internal UnsafeHashMap<TKey, TValue> OwnNative<TKey, TValue>(UnsafeHashMap<TKey, TValue> buffer)
            where TKey : unmanaged, IEquatable<TKey> where TValue : unmanaged => Add(buffer, workerSafe: true);

        private T Add<T>(T buffer, bool workerSafe) where T : IDisposable
        {
            if (_buffers == null) throw new ObjectDisposedException(nameof(BufferScope));
            _buffers.Add(new OwnedBuffer(buffer, workerSafe));
            return buffer;
        }

        public NativeArray<T> AllocateArray<T>(int length,
            NativeArrayOptions options = NativeArrayOptions.ClearMemory) where T : struct
        {
            if (length < 0) throw new ArgumentOutOfRangeException(nameof(length));
            return OwnNative(new NativeArray<T>(length, Allocator.Persistent, options));
        }

        public NativeList<T> AllocateList<T>(int capacity = 0) where T : unmanaged
        {
            if (capacity < 0) throw new ArgumentOutOfRangeException(nameof(capacity));
            return Add(new NativeList<T>(capacity, Allocator.Persistent), workerSafe: true);
        }

        public void Dispose()
        {
            List<OwnedBuffer> buffers = _buffers;
            if (buffers == null) return;
            _buffers = null;

            for (int i = buffers.Count - 1; i >= 0; i--)
            {
                try { buffers[i].Value?.Dispose(); }
                catch { /* Cleanup must not replace the operation result. */ }
            }
            buffers.Clear();
        }
    }
}
