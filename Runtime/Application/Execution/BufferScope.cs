using System;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;

namespace ECSave.Application.Execution
{
    internal interface IWorkerSafeDisposable : IDisposable { }

    /// <summary>Owns per-operation disposable buffers and releases them together.</summary>
    internal sealed class BufferScope : IDisposable
    {
        private interface IBufferBucket
        {
            void DisposeAt(int index);
        }

        private sealed class BufferBucket<T> : IBufferBucket where T : struct, IDisposable
        {
            private readonly List<T> _items = new List<T>();

            internal int Add(T item)
            {
                int index = _items.Count;
                _items.Add(item);
                return index;
            }

            public void DisposeAt(int index) => _items[index].Dispose();
        }

        private readonly struct OwnedBuffer
        {
            internal readonly object Target;
            internal readonly int Index;
            internal readonly bool WorkerSafe;

            internal OwnedBuffer(IDisposable value, bool workerSafe)
            {
                Target = value;
                Index = -1;
                WorkerSafe = workerSafe;
            }

            internal OwnedBuffer(IBufferBucket bucket, int index, bool workerSafe)
            {
                Target = bucket;
                Index = index;
                WorkerSafe = workerSafe;
            }
        }

        private List<OwnedBuffer> _buffers;
        private Dictionary<Type, IBufferBucket> _buckets;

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
                    if (!entry.WorkerSafe && !(entry.Target is BufferScope child && child.CanDisposeOnWorker)) return false;
                return true;
            }
        }

        public T Own<T>(T buffer) where T : IDisposable => Add(buffer, workerSafe: buffer is IWorkerSafeDisposable);

        internal T OwnJobBuffer<T>(T buffer) where T : INativeDisposable => Add(buffer, workerSafe: true);

        internal NativeArray<T> OwnNative<T>(NativeArray<T> buffer) where T : struct => AddNative(buffer);
        internal NativeList<T> OwnNative<T>(NativeList<T> buffer) where T : unmanaged => AddNative(buffer);
        internal NativeParallelHashSet<T> OwnNative<T>(NativeParallelHashSet<T> buffer) where T : unmanaged, IEquatable<T> =>
            AddNative(buffer);
        internal NativeParallelHashMap<TKey, TValue> OwnNative<TKey, TValue>(NativeParallelHashMap<TKey, TValue> buffer)
            where TKey : unmanaged, IEquatable<TKey> where TValue : unmanaged => AddNative(buffer);
        internal UnsafeHashMap<TKey, TValue> OwnNative<TKey, TValue>(UnsafeHashMap<TKey, TValue> buffer)
            where TKey : unmanaged, IEquatable<TKey> where TValue : unmanaged => AddNative(buffer);

        private T Add<T>(T buffer, bool workerSafe) where T : IDisposable
        {
            if (_buffers == null) throw new ObjectDisposedException(nameof(BufferScope));
            _buffers.Add(new OwnedBuffer(buffer, workerSafe));
            return buffer;
        }

        private T AddNative<T>(T buffer) where T : struct, IDisposable
        {
            if (_buffers == null) throw new ObjectDisposedException(nameof(BufferScope));
            _buckets ??= new Dictionary<Type, IBufferBucket>(8);
            var type = typeof(T);
            if (!_buckets.TryGetValue(type, out var existing))
            {
                var created = new BufferBucket<T>();
                _buckets[type] = created;
                existing = created;
            }
            var bucket = (BufferBucket<T>)existing;
            _buffers.Add(new OwnedBuffer(bucket, bucket.Add(buffer), workerSafe: true));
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
            return AddNative(new NativeList<T>(capacity, Allocator.Persistent));
        }

        public void Dispose()
        {
            List<OwnedBuffer> buffers = _buffers;
            if (buffers == null) return;
            _buffers = null;
            _buckets = null;

            for (int i = buffers.Count - 1; i >= 0; i--)
            {
                var entry = buffers[i];
                try
                {
                    if (entry.Index >= 0) ((IBufferBucket)entry.Target).DisposeAt(entry.Index);
                    else ((IDisposable)entry.Target)?.Dispose();
                }
                catch { /* Cleanup must not replace the operation result. */ }
            }
            buffers.Clear();
        }
    }
}
