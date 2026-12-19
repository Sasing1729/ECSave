using System;
using ECSave.Application.Execution;
using ECSave.Dod.Jobs;
using Unity.Collections;
using Unity.Entities;
using Unity.Profiling;

namespace ECSave.Application.Tracking
{
    internal sealed class LoadStartColumns : LoadStartStorage<CopyPiSlotColumnsJob>
    {
        internal LoadStartColumns() : base(Allocate, PiStateManager.SlotAllocationWork, PiStateManager.SlotReuseWork) { }

        internal static CopyPiSlotColumnsJob Allocate(BufferScope buffers, int length) => new CopyPiSlotColumnsJob
        {
            Keys = buffers.AllocateArray<StoredPersistentId>(length, NativeArrayOptions.UninitializedMemory),
            Entities = buffers.AllocateArray<Entity>(length, NativeArrayOptions.UninitializedMemory),
            Generations = buffers.AllocateArray<uint>(length, NativeArrayOptions.UninitializedMemory),
            Flags = buffers.AllocateArray<byte>(length, NativeArrayOptions.UninitializedMemory)
        };
    }

    internal sealed class LoadRegionStorage : LoadStartStorage<NativeArray<Entity>>
    {
        internal static readonly ProfilerMarker Allocation = new ProfilerMarker("ECSave.Load.L0.RegionAllocation");
        internal static readonly ProfilerMarker Reuse = new ProfilerMarker("ECSave.Load.L0.RegionReuse");

        internal LoadRegionStorage() : base((buffers, count) =>
            buffers.AllocateArray<Entity>(count, NativeArrayOptions.UninitializedMemory), Allocation, Reuse) { }
    }

    internal abstract class LoadStartStorage<T> : IDisposable where T : struct
    {
        private readonly Func<BufferScope, int, T> _allocate;
        private readonly ProfilerMarker _allocation;
        private readonly ProfilerMarker _reuse;
        private int _length;

        protected LoadStartStorage(Func<BufferScope, int, T> allocate, ProfilerMarker allocation, ProfilerMarker reuse)
        {
            _allocate = allocate;
            _allocation = allocation;
            _reuse = reuse;
        }

        internal const int MaximumRetainedRows = 131_072;
        private readonly object _gate = new object();
        private BufferScope _storage;
        private T _value;
        private bool _leased;
        private bool _disposed;

        internal T Acquire(BufferScope operation, int length)
        {
            lock (_gate)
            {
                if (_disposed) throw new ObjectDisposedException(nameof(LoadStartStorage<T>));
                if (operation.IsDisposed) throw new ObjectDisposedException(nameof(BufferScope));
                if (!_leased && _storage != null && _length != length) ReleaseStorage();
                if (_leased || length < PiStateManager.ParallelCopyThreshold || length > MaximumRetainedRows)
                {
                    using (_allocation.Auto()) return _allocate(operation, length);
                }

                if (_storage != null)
                {
                    using var timing = _reuse.Auto();
                    return LeaseTo(operation);
                }

                using (_allocation.Auto())
                {
                    var storage = new BufferScope();
                    try
                    {
                        _value = _allocate(storage, length);
                        _length = length;
                    }
                    catch
                    {
                        storage.Dispose();
                        throw;
                    }
                    _storage = storage;
                }
                return LeaseTo(operation);
            }
        }

        private T LeaseTo(BufferScope operation)
        {
            operation.Own(new Lease(this));
            _leased = true;
            return _value;
        }

        private sealed class Lease : IWorkerSafeDisposable
        {
            private readonly LoadStartStorage<T> _owner;
            internal Lease(LoadStartStorage<T> owner) => _owner = owner;

            public void Dispose()
            {
                lock (_owner._gate)
                {
                    _owner._leased = false;
                    if (_owner._disposed) _owner.ReleaseStorage();
                }
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                _disposed = true;
                if (!_leased) ReleaseStorage();
            }
        }

        private void ReleaseStorage()
        {
            _storage?.Dispose();
            _storage = null;
            _value = default;
        }
    }
}
