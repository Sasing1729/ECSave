using System;
using System.Collections.Generic;
using ECSave.Application.Execution;
using ECSave.Application.Registry;
using ECSave.Application.Save;
using ECSave.Codec;
using ECSave.Codec.Store;
using ECSave.Dod.Jobs;
using ECSave.Dod.Store;
using ECSave.EcsGateway.Managed;
using ECSave.Registration;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;

namespace ECSave
{
    public sealed class SnapshotHandle : IDisposable
    {
        private readonly SaveSystemLifetime _lifetime;
        private readonly World _world;
        private readonly BufferScope _storage = new BufferScope();
        private readonly List<EntityQuery> _queries = new List<EntityQuery>();
        private readonly SnapshotCaptureSchedule _schedule;
        private readonly ScheduledValueSnapshot _output;
        private readonly NativeArray<PersistentIdSnapshotEntry> _piStates;
        private readonly NativeHashMap<long, int> _slotsByType;
        private BufferScope _scratch;
        private JobHandle _capture;
        private bool _disposed;

        internal SnapshotHandle(SaveSystemLifetime lifetime)
        {
            if (lifetime == null) throw new ArgumentNullException(nameof(lifetime));
            _world = lifetime.RequireSnapshotWorld();
            _lifetime = lifetime;
            try
            {
                var types = lifetime.Registry.View.Types;
                _slotsByType = _storage.Own(new NativeHashMap<long, int>(types.Length, Allocator.Persistent));
                for (int slot = 0; slot < types.Length; slot++)
                {
                    var type = EcsTypes.GetRuntimeType(types[slot].TypeIndex);
                    if (!_slotsByType.TryAdd(BurstRuntime.GetHashCode64(type), slot))
                        throw new InvalidOperationException($"The snapshot type key for '{type.FullName}' is ambiguous.");
                }
                _piStates = _storage.Own(lifetime.PiState.CopyPersistentIdStates(Allocator.Persistent));
                _output = new ScheduledValueSnapshot
                {
                    Types = _storage.AllocateArray<TypeSnapshot>(types.Length),
                    Entities = _storage.AllocateList<Entity>(), Values = _storage.AllocateList<byte>(),
                    EnableStates = _storage.AllocateList<bool>(), BufferRanges = _storage.AllocateList<int2>(),
                    SharedValueIds = _storage.AllocateList<int>(), ChunkEntities = _storage.AllocateList<Entity>(),
                    ChunkGroupMemberRanges = _storage.AllocateList<int2>(),
                };
                _schedule = new SnapshotCaptureSchedule(_storage.Own(new NativeReference<SnapshotPublicationResult>(Allocator.Persistent)));
            }
            catch
            {
                _storage.Dispose();
                throw;
            }
        }

        public bool IsCreated => !_disposed;

        public SnapshotReader Reader
        {
            get
            {
                RequireAvailable();
                return new SnapshotReader(_output, _piStates.AsReadOnly(), _slotsByType.AsReadOnly(), _schedule.Publication);
            }
        }

        public unsafe JobHandle ScheduleCapture(JobHandle dependency)
        {
            RequireAvailable();
            _lifetime.RequireSnapshotWorld();
            if (_scratch != null)
                throw new InvalidOperationException("This snapshot handle has already reserved a capture.");

            _scratch = new BufferScope();
            try
            {
                var counters = _scratch.AllocateArray<int>(2);
                var records = _scratch.AllocateArray<ErrorRecord>(ErrorBuffer.Capacity);
                var buffer = _scratch.AllocateArray<ErrorBuffer>(1);
                var count = (int*)counters.GetUnsafePtr();
                buffer[0] = new ErrorBuffer
                {
                    Records = (ErrorRecord*)records.GetUnsafePtr(), Count = count, DroppedCount = count + 1,
                };
                var errors = new ErrorWriter((ErrorBuffer*)buffer.GetUnsafePtr());
                var sharedIds = _scratch.Own(new NativeHashMap<int, int>(0, Allocator.Persistent));
                _capture = _schedule.Schedule(dependency, counters, records,
                    (ref JobHandle pending) => ScheduleTypes(sharedIds, errors, ref pending));
                return _capture;
            }
            catch
            {
                ReleaseCaptureResources();
                throw;
            }
        }

        public NativeArray<T> ResolveSharedComponentValues<T>(Allocator allocator) where T : unmanaged, ISharedComponentData
        {
            RequireAvailable();
            if (!_capture.IsCompleted) return default;
            _capture.Complete();
            ReleaseCaptureResources();
            var reader = Reader;
            int count = reader.GetSharedComponentIndices<T>().ValueCount;
            if (count == 0) return default;

            var source = reader.GetSharedValues<T>();
            var copy = new NativeArray<T>(count, allocator);
            for (int index = 0; index < source.Length; index++) copy[index] = source[index];
            return copy;
        }

        public void Dispose() => Dispose(default);

        public void Dispose(JobHandle lastReadDependency)
        {
            SaveSystemLifetime.RequireMainThread();
            if (_disposed) return;
            JobHandle.CombineDependencies(_capture, lastReadDependency).Complete();
            CheckReadJobsCompleted();
            _disposed = true;
            try { ReleaseCaptureResources(); }
            finally { _storage.Dispose(); }
        }

        private void ScheduleTypes(NativeHashMap<int, int> sharedIds, ErrorWriter errors, ref JobHandle pending)
        {
            var registry = _lifetime.Registry.View;
            var schedulers = _lifetime.Registry.Schedulers;
            var manager = EcsWorld.GetEntityManager(_world);
            var entityType = EcsTypes.GetEntityTypeHandle(manager);
            for (int slot = 0; slot < registry.TypeCount; slot++)
            {
                var type = registry.Types[slot];
                if (!RegisteredTypeQueries.TryCreate(manager, registry, type, true, out var query, out var checkPresence))
                    continue;
                _queries.Add(query);
                int alignment = EcsTypes.GetSnapshotValueAlignment(type.TypeIndex);
                switch (type.Kind)
                {
                    case TypeKind.Component:
                    case TypeKind.Buffer:
                        var typeAccess = EcsTypes.GetValueReadAccess(manager, type.Kind, type.TypeIndex);
                        pending = CaptureScheduledValues.Schedule(query, entityType, typeAccess, type, alignment, slot,
                            checkPresence.HasValue, _output, errors, pending);
                        break;
                    case TypeKind.SharedComponent:
                        var sharedType = EcsTypes.GetSharedComponentReadHandle(manager, type.TypeIndex);
                        pending = CaptureScheduledSharedValues.Schedule(query, entityType, sharedType, type.TypeIndex,
                            type.RuntimeSize, alignment, slot, _output, sharedIds, errors, pending);
                        break;
                    case TypeKind.ChunkComponent:
                        if (schedulers[type.KernelIndex] is not IScheduledChunkSnapshotCaptureScheduler scheduler)
                            throw new InvalidOperationException("Regenerate the Chunk Component scheduler before capturing a snapshot.");
                        var args = new ScheduledChunkSnapshotCaptureArgs(manager, query, type, slot, _output, errors);
                        pending = CaptureScheduledChunkValues.Schedule(scheduler, args, pending);
                        break;
                }
            }
        }

        private void ReleaseCaptureResources()
        {
            try
            {
                if (EcsWorld.IsCreated(_world))
                    foreach (var query in _queries) EcsQueries.Dispose(query);
            }
            finally
            {
                _queries.Clear();
                _scratch?.Dispose();
            }
        }

        private void RequireAvailable()
        {
            SaveSystemLifetime.RequireMainThread();
            if (_disposed) throw new ObjectDisposedException(nameof(SnapshotHandle));
        }

        private void CheckReadJobsCompleted()
        {
#if ENABLE_UNITY_COLLECTIONS_CHECKS
            AtomicSafetyHandle.CheckDeallocateAndThrow(NativeArrayUnsafeUtility.GetAtomicSafetyHandle(_output.Types));
            AtomicSafetyHandle.CheckDeallocateAndThrow(NativeArrayUnsafeUtility.GetAtomicSafetyHandle(_piStates));
            CheckList(_output.Entities);
            CheckList(_output.Values);
            CheckList(_output.EnableStates);
            CheckList(_output.BufferRanges);
            CheckList(_output.SharedValueIds);
            CheckList(_output.ChunkEntities);
            CheckList(_output.ChunkGroupMemberRanges);
#endif
        }

#if ENABLE_UNITY_COLLECTIONS_CHECKS
        private static void CheckList<T>(NativeList<T> list) where T : unmanaged =>
            AtomicSafetyHandle.CheckDeallocateAndThrow(NativeListUnsafeUtility.GetAtomicSafetyHandle(ref list));
#endif
    }
}
