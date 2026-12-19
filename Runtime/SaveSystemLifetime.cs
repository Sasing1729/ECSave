using System;
using System.Threading;
using ECSave.Application.BaseSource;
using ECSave.Application.Diagnostics;
using ECSave.Application.Registry;
using ECSave.Application.Tracking;
using ECSave.Dod.Store;
using ECSave.EcsGateway.Managed;
using ECSave.Model;
using Unity.Entities;
using UnityEngine;

namespace ECSave
{
    internal sealed class SaveSystemLifetime : IDisposable
    {
        private readonly World _world;
        private readonly ulong _worldSequence;
        private OperationLease _activeOperation;
        private bool _disposed;
        private bool _waitingForBaseState;

        internal CompiledRegistry Registry { get; }
        internal PiStateManager PiState { get; }
        internal TrackingCoordinator Tracking { get; }
        internal BaseStateRecorder BaseState { get; }
        internal BaseSourceSettings BaseSourceSettings { get; }
        internal OperationResultLog ResultLog { get; }
        internal bool IsWorldCreated => EcsWorld.IsCreated(_world);
        internal bool CanExecute => IsMainThread && !_disposed && IsWorldCreated;

        internal void RequireTrackingMutation()
        {
            RequireSnapshotWorld();
            if (_activeOperation != null)
                throw new InvalidOperationException("Tracking cannot be changed during a Save or Load operation.");
        }

        internal void RequireSubSceneRegistration()
        {
            RequireSnapshotWorld();
            if (_activeOperation != null && !_waitingForBaseState)
                throw new InvalidOperationException("SubScene instances can only be registered during Load's Base State wait.");
        }

        internal void SetWaitingForBaseState(bool waiting)
        {
            RequireMainThread();
            _waitingForBaseState = waiting;
        }

        internal World RequireSnapshotWorld()
        {
            RequireMainThread();
            if (_disposed) throw new ObjectDisposedException(nameof(SaveSystemLifetime));
            if (!IsWorldCreated) throw new ObjectDisposedException(nameof(World));
            return _world;
        }

        private SaveSystemLifetime(World world, ulong worldSequence, CompiledRegistry registry,
            PiStateManager state, TrackingCoordinator tracking, BaseStateRecorder baseState,
            BaseSourceSettings baseSourceSettings, OperationResultLog resultLog)
        {
            _world = world;
            _worldSequence = worldSequence;
            Registry = registry;
            PiState = state;
            Tracking = tracking;
            BaseState = baseState;
            BaseSourceSettings = baseSourceSettings;
            ResultLog = resultLog;
        }

        internal static SaveSystemLifetime Create(World world, SaveDefinition definition, PiAllocator<Xxh3PiHasher> allocator,
            LockSchemaLayouts lockData = null, IDerivedIdentityLookup derived = null,
            ILogSink logSink = null)
        {
            RequireMainThread();
            if (world == null) throw new ArgumentNullException(nameof(world));
            if (!EcsWorld.IsCreated(world)) throw new ObjectDisposedException(nameof(world));
            ulong worldSequence = EcsWorld.GetSequenceNumber(world);
            SaveSystemRegistry.RequireAvailable(worldSequence);
            var registry = CompiledRegistryBuilder.Build(definition, lockData);
            PiStateManager state = null;
            TrackingCoordinator tracking = null;
            BaseStateRecorder baseState = null;
            try
            {
                state = new PiStateManager(allocator);
                var view = registry.View;
                if (definition.RuntimeSettings.BaseSource != null)
                {
                    baseState = new BaseStateRecorder(EcsWorld.GetEntityManager(world), in view);
                    baseState.AttachToInitialization(world);
                }
                tracking = new TrackingCoordinator(world, state, in view, derived ?? baseState);
                baseState?.ReleaseUnloadedThrough(tracking);
                tracking.AttachToSimulation();
                var lifetime = new SaveSystemLifetime(world, worldSequence, registry, state, tracking, baseState,
                    definition.RuntimeSettings.BaseSource,
                    new OperationResultLog(logSink, definition.LogWarnings, definition.LogFailures));
                SaveSystemRegistry.Register(worldSequence, world);
                return lifetime;
            }
            catch
            {
                Release(baseState, tracking, state, registry);
                throw;
            }
        }

        internal FailureKind? TryBeginOperation(out OperationLease lease)
        {
            lease = null;
            if (!CanExecute)
                return FailureKind.ContractViolation;
            if (_activeOperation != null) return FailureKind.ConcurrentExecution;

            var operation = new OperationLease(this);
            if (Interlocked.CompareExchange(ref _activeOperation, operation, null) != null)
                return FailureKind.ConcurrentExecution;
            Tracking.OperationActive = true;
            lease = operation;
            return null;
        }

        public void Dispose()
        {
            RequireMainThread();
            if (_disposed) return;
            if (_activeOperation != null)
                throw new InvalidOperationException("The save system cannot be disposed during a Save or Load operation.");
            _disposed = true;
            try { Release(BaseState, Tracking, PiState, Registry); }
            finally { SaveSystemRegistry.Unregister(_worldSequence, _world); }
        }

        internal static bool IsMainThread => AsyncExecution.IsMainThread;

        internal static void RequireMainThread()
        {
            if (!IsMainThread) throw new InvalidOperationException("The save system lifetime is managed on the Unity main thread.");
        }

        internal sealed class OperationLease : IDisposable
        {
            private readonly SaveSystemLifetime _lifetime;

            internal OperationLease(SaveSystemLifetime lifetime) => _lifetime = lifetime;

            public void Dispose()
            {
                if (Interlocked.CompareExchange(ref _lifetime._activeOperation, null, this) == this)
                    _lifetime.Tracking.OperationActive = false;
            }
        }

        private static void Release(BaseStateRecorder baseState, TrackingCoordinator tracking, PiStateManager state,
            CompiledRegistry registry)
        {
            try { baseState?.Dispose(); }
            finally
            {
                try { tracking?.Dispose(); }
                finally
                {
                    try { state?.Dispose(); }
                    finally { registry.Dispose(); }
                }
            }
        }
    }
}
