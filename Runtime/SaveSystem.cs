#if ECSAVE_HAS_UNITASK && !ECSAVE_USE_AWAITABLE
using Cysharp.Threading.Tasks;
#endif
using System;
using System.Threading;
using ECSave.Application.BaseSource;
using ECSave.Application.Execution;
using ECSave.Application.Load;
using ECSave.Application.Pipeline;
using ECSave.Application.Registry;
using ECSave.Application.Save;
using ECSave.Dod.Store;
using ECSave.EcsGateway.Managed;
using ECSave.Model;
using ECSave.Registration;
using Unity.Entities;
using Unity.Profiling;
using UnityEngine;

namespace ECSave
{
    public sealed class SaveSystem : IDisposable
    {
        internal static readonly ProfilerMarker AsyncAdmissionWork = new ProfilerMarker("ECSave.AsyncOperation.Admission");

        private readonly SaveDefinition _definition;
        private readonly byte[] _worldIdentity;
        private readonly LockSchemaLayouts _schemas;
        private readonly string _migrationScope;

        internal SaveSystemLifetime Lifetime { get; }

        public SaveSystem(World world, SaveScope scope, WorldIdentity worldIdentity = default)
            : this(world, scope, worldIdentity, null)
        {
        }

        public SaveSystem(World world, SaveScope scope, WorldIdentity worldIdentity, ILogSink logSink)
            : this(world, BuildDefinition(world, scope), worldIdentity, logSink, LockSchemaLayouts.Generated)
        {
            _migrationScope = scope.GetType().Assembly.GetName().Name + ":" + scope.GetType().FullName;
            KernelRegistry.Freeze();
        }

        internal SaveSystem(World world, SaveDefinition definition, WorldIdentity identity, ILogSink logSink, LockSchemaLayouts schemas,
            string migrationScope = null)
        {
            _definition = definition ?? throw new ArgumentNullException(nameof(definition));
            _schemas = schemas;
            _migrationScope = migrationScope;
            _worldIdentity = identity.ToUtf8();
            var settings = definition.RuntimeSettings;
            foreach (var type in definition.IdentityTypes)
                if (!IdentityTypeTable.TryGet(type, out _))
                    throw new InvalidOperationException($"No generated identity TypeKey was registered for '{type.FullName}'. Run schema update and rebuild.");
            var allocator = settings.IdAllocation switch
            {
                SaveIdAllocation.Seed => PiAllocator<Xxh3PiHasher>.Seed(settings.AllocationValue),
                SaveIdAllocation.Sequence => PiAllocator<Xxh3PiHasher>.Sequence(settings.AllocationValue),
                _ => PiAllocator<Xxh3PiHasher>.NonDeterministic(),
            };
            Lifetime = SaveSystemLifetime.Create(world, definition, allocator, _schemas, logSink: logSink);
            Tracking = new TrackingService(Lifetime);
            BaseSource = new BaseSourceService(Lifetime);
        }

        public TrackingService Tracking { get; }
        public BaseSourceService BaseSource { get; }

        public SaveResult Save(ISaveStorage storage, SaveOptions options = default)
        {
            var failure = Begin(storage, true, new ExecutionOptions(detectUnregisteredTypes: options.DetectUnregisteredTypes),
                default, out var execution);
            if (failure.HasValue) return RejectSave(failure.Value);
            var operation = CreateSave(storage);
            return execution.Run(operation, Lifetime.Tracking, operation.ResolveFailure);
        }

#if ECSAVE_HAS_UNITASK && !ECSAVE_USE_AWAITABLE
        public UniTask<SaveResult> SaveAsync(ISaveStorage storage, SaveOptions options = default, CancellationToken ct = default)
#else
        public Awaitable<SaveResult> SaveAsync(ISaveStorage storage, SaveOptions options = default, CancellationToken ct = default)
#endif
        {
            OperationExecution execution;
            SaveOperation operation;
            using (AsyncAdmissionWork.Auto())
            {
                var failure = Begin(storage, true, new ExecutionOptions(detectUnregisteredTypes: options.DetectUnregisteredTypes),
                    ct, out execution);
                if (failure.HasValue) return RejectSaveAsync(failure.Value);
                operation = CreateSave(storage);
            }
            return execution.RunAsync(operation, Lifetime.Tracking, operation.ResolveFailure);
        }

        public LoadResult Load(ISaveStorage storage, RestoreRegion region = default, LoadOptions options = default)
        {
            var failure = Begin(storage, IsValid(options), LoadExecutionOptions(options), default, out var execution);
            if (failure.HasValue) return RejectLoad(failure.Value);
            var request = new LoadReadRequest(storage.OpenRead, _definition.RuntimeSettings.CompressionEnabled);
            return execution.Run(CreateLoad(region), request, LoadOperationPipeline.ResolveFailure);
        }

#if ECSAVE_HAS_UNITASK && !ECSAVE_USE_AWAITABLE
        public UniTask<LoadResult> LoadAsync(ISaveStorage storage, RestoreRegion region = default,
#else
        public Awaitable<LoadResult> LoadAsync(ISaveStorage storage, RestoreRegion region = default,
#endif
            LoadOptions options = default, CancellationToken ct = default)
        {
            OperationExecution execution;
            LoadReadRequest request;
            IStage<LoadReadRequest, LoadResult> operation;
            using (AsyncAdmissionWork.Auto())
            {
                var failure = Begin(storage, IsValid(options), LoadExecutionOptions(options), ct, out execution);
                if (failure.HasValue) return RejectLoadAsync(failure.Value);
                request = new LoadReadRequest(storage.OpenRead, _definition.RuntimeSettings.CompressionEnabled);
                operation = CreateLoad(region);
            }
            return execution.RunAsync(operation, request, LoadOperationPipeline.ResolveFailure);
        }

        public void Dispose() => Lifetime.Dispose();

        private static SaveDefinition BuildDefinition(World world, SaveScope scope)
        {
            SaveSystemLifetime.RequireMainThread();
            if (world == null) throw new ArgumentNullException(nameof(world));
            if (scope == null) throw new ArgumentNullException(nameof(scope));
            if (!EcsWorld.IsCreated(world)) throw new ObjectDisposedException(nameof(world));
            SaveSystemRegistry.RequireAvailable(EcsWorld.GetSequenceNumber(world));
            return scope.Build();
        }

        private FailureKind? Begin(ISaveStorage storage, bool valid, ExecutionOptions options, CancellationToken ct,
            out OperationExecution execution)
        {
            execution = null;
            if (!Lifetime.CanExecute || storage == null || !valid) return FailureKind.ContractViolation;
            var resolver = Lifetime.BaseState == null ? null : new BaseSourceResolver(Lifetime.BaseState, Lifetime.BaseSourceSettings,
                Lifetime.Registry, Lifetime.Tracking, BaseSource.StreamingProvider, Lifetime.SetWaitingForBaseState);
            return OperationExecution.TryBegin(Lifetime, options, out execution, ct, baseState: resolver);
        }

        private SaveOperation CreateSave(ISaveStorage storage) => new SaveOperation(_definition.GameDataVersion, _worldIdentity,
            _definition.EntitySelections, Lifetime.Registry.Schedulers, _definition.RuntimeSettings.CompressionEnabled,
            storage, _definition.IgnoredUnregisteredTypes, _definition.RuntimeSettings);

        private Application.Pipeline.IStage<LoadReadRequest, LoadResult> CreateLoad(RestoreRegion region) =>
            LoadOperationPipeline.Create(Lifetime.Tracking, Lifetime.Registry, region, _definition.GameDataVersion, _worldIdentity, _schemas,
                _definition.RuntimeSettings.CapacityWarnAt, _definition.RuntimeSettings.CapacityLimit, Tracking.MappingProvider,
                Lifetime.BaseState == null ? null : (services, manager) => new LoadBaseSourceIntegration(Lifetime,
                    (BaseSourceResolver)services.BaseStateWaiter, services.Buffers, manager, _schemas, region), _migrationScope);

        private ExecutionOptions LoadExecutionOptions(LoadOptions options) => new ExecutionOptions(options.FixedTypeRepair,
            collectPostLoadMappings: SaveSystemLifetime.IsMainThread && Tracking.CollectPostLoadMappings);

        private static bool IsValid(LoadOptions options) =>
            options.FixedTypeRepair is FixedTypeRepairMode.Repair or FixedTypeRepairMode.Fail;

        private SaveResult RejectSave(FailureKind failure)
        {
            var result = new SaveResult(ResultKind.Failure, failure);
            if (SaveSystemLifetime.IsMainThread) Lifetime.ResultLog.Write(result);
            return result;
        }

        private LoadResult RejectLoad(FailureKind failure)
        {
            var result = new LoadResult(ResultKind.Failure, failure);
            if (SaveSystemLifetime.IsMainThread) Lifetime.ResultLog.Write(result);
            return result;
        }

#if ECSAVE_HAS_UNITASK && !ECSAVE_USE_AWAITABLE
        private async UniTask<SaveResult> RejectSaveAsync(FailureKind failure)
#else
        private async Awaitable<SaveResult> RejectSaveAsync(FailureKind failure)
#endif
        {
            await AsyncExecution.MainThreadAsync();
            return RejectSave(failure);
        }

#if ECSAVE_HAS_UNITASK && !ECSAVE_USE_AWAITABLE
        private async UniTask<LoadResult> RejectLoadAsync(FailureKind failure)
#else
        private async Awaitable<LoadResult> RejectLoadAsync(FailureKind failure)
#endif
        {
            await AsyncExecution.MainThreadAsync();
            return RejectLoad(failure);
        }
    }
}
