using System.Collections.Generic;
using ECSave.Application.Execution;
using ECSave.Application.Registry;
using ECSave.Application.Tracking;
using ECSave.Dod.Jobs;
using ECSave.Dod.Store;
using ECSave.EcsGateway.Managed;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Profiling;

namespace ECSave.Application.Load
{
    /// <summary>Read-only inputs captured on the main thread before Load starts waiting.</summary>
    internal sealed class LoadStartSnapshot
    {
        private const int ParallelRegionThreshold = 16_384;
        internal static readonly ProfilerMarker RegionCount = new ProfilerMarker("ECSave.Load.L0.RegionCount");
        internal static readonly ProfilerMarker RegionWork = new ProfilerMarker("ECSave.Load.L0.Region");
        internal static readonly ProfilerMarker PiCopyWaitWork = new ProfilerMarker("ECSave.Load.L0.PiCopyWait");
        internal static readonly ProfilerMarker PiCopyWork = new ProfilerMarker("ECSave.Load.L0.PiCopy");
        internal static readonly ProfilerMarker RegionIndexWork = new ProfilerMarker("ECSave.Load.L0.RegionIndex");
        internal static readonly ProfilerMarker RegisteredMatchWork = new ProfilerMarker("ECSave.Load.L0.RegisteredMatches");
        private readonly BufferScope _buffers;
        private NativeParallelHashSet<Entity> _region;
        private BufferScope _candidateStorage;
        private List<NativeArray<Entity>> _registrationCandidates;
        private bool _allRegionEntitiesRegistered;
        private int _candidateCount;
        private NativeParallelHashSet<Entity>.ReadOnly _registeredMatches;
        internal AutoPiBindings AutoBindings { get; }
        internal EntityQuery? TrackedMappingTargets { get; }
        internal bool HasPendingRegistrationIndex => _candidateStorage != null;

        internal NativeArray<Entity>.ReadOnly Region { get; }
        internal LoadTrackingProjection Tracking { get; }
        internal NativeParallelHashSet<Entity>.ReadOnly RegisteredMatches
        {
            get
            {
                IndexRegisteredMatches();
                return _registeredMatches;
            }
        }
        internal NativeParallelHashSet<Entity>.ReadOnly SingletonMatches { get; private set; }

        private LoadStartSnapshot(NativeArray<Entity>.ReadOnly region, BufferScope buffers,
            AutoPiBindings autoBindings, LoadTrackingProjection tracking, EntityQuery? trackedMappingTargets)
        {
            Region = region;
            _buffers = buffers;
            AutoBindings = autoBindings;
            Tracking = tracking;
            TrackedMappingTargets = trackedMappingTargets;
        }

        internal static LoadStartSnapshot Capture(EntityManager manager, PiStateManager state, BufferScope buffers,
            in RestoreRegion region, in CompiledRegistryView registry, LoadTrackingProjection tracking = null,
            EntityQuery? trackedMappingTargets = null)
        {
            var match = region.Match;
            CompiledRegistryView? fullRestoreRegistry = region.DeletePolicy == DeletePolicy.FullRestore ? registry : null;
            LoadStartSnapshot result;
            if (match.IsEmpty)
                result = Capture(manager, state, buffers, tracking: tracking, fullRestoreRegistry: fullRestoreRegistry,
                    trackedMappingTargets: trackedMappingTargets);
            else if (!RegisteredTypeQueries.TryCreateSelection(manager, in match, out var query))
                result = CaptureRegion(manager, state, buffers, buffers.AllocateArray<Entity>(0).AsReadOnly(), tracking,
                    fullRestoreRegistry, trackedMappingTargets: trackedMappingTargets);
            else using (query) result = Capture(manager, state, buffers, query, tracking, fullRestoreRegistry, trackedMappingTargets);

            if (region.DeletePolicy != DeletePolicy.Merge)
            {
                foreach (var type in registry.Types)
                {
                    if (!type.RestoreToExistingSingleton) continue;
                    result.SingletonMatches = result.CaptureRegisteredMatches(manager, in registry, singletonOnly: true);
                    break;
                }
            }
            return result;
        }

        internal static LoadStartSnapshot Capture(EntityManager manager, PiStateManager state, BufferScope buffers,
            EntityQuery? regionQuery = null, LoadTrackingProjection tracking = null,
            CompiledRegistryView? fullRestoreRegistry = null, EntityQuery? trackedMappingTargets = null)
        {
            using var eligible = EcsQueries.CreateLoadMappingTargets(manager);
            if (regionQuery is not EntityQuery filter)
            {
                var captured = CaptureEntireRegion(manager, eligible, state, buffers, out var bindings);
                return CaptureRegion(manager, state, buffers, captured, tracking, fullRestoreRegistry, eligible, bindings, trackedMappingTargets);
            }

            NativeArray<Entity> region;
            int count = 0;
            using (RegionWork.Auto())
            {
                region = buffers.OwnNative(EcsQueries.ReadLoadRegion(manager, filter, Allocator.Persistent));
                for (int i = 0; i < region.Length; i++)
                {
                    var entity = region[i];
                    if (!EcsQueries.MatchesArchetype(eligible, entity)) continue;
                    if (count != i) region[count] = entity;
                    count++;
                }
            }
            return CaptureRegion(manager, state, buffers, region.GetSubArray(0, count).AsReadOnly(), tracking, fullRestoreRegistry,
                trackedMappingTargets: trackedMappingTargets);
        }

        private static NativeArray<Entity>.ReadOnly CaptureEntireRegion(EntityManager manager, EntityQuery eligible,
            PiStateManager state, BufferScope buffers, out AutoPiBindings bindings)
        {
            JobHandle copy;
            using (PiCopyWork.Auto()) bindings = new AutoPiBindings(state, buffers, out copy);
            try
            {
                if (!copy.IsCompleted) JobHandle.ScheduleBatchedJobs();
                using (RegionWork.Auto())
                {
                    int count;
                    using (RegionCount.Auto()) count = EcsQueries.CountMatchingEntities(eligible);
                    if (count >= ParallelRegionThreshold)
                    {
                        var region = state.AcquireLoadRegion(buffers, count);
                        EcsQueries.GatherEntireLoadRegion(manager, eligible, region);
                        return region.AsReadOnly();
                    }
                    return buffers.OwnNative(EcsQueries.ReadLoadRegion(manager, eligible, Allocator.Persistent)).AsReadOnly();
                }
            }
            finally
            {
                using (PiCopyWaitWork.Auto()) copy.Complete();
            }
        }

        private static LoadStartSnapshot CaptureRegion(EntityManager manager, PiStateManager state, BufferScope buffers,
            NativeArray<Entity>.ReadOnly region, LoadTrackingProjection tracking,
            CompiledRegistryView? fullRestoreRegistry, EntityQuery? entireRegion = null, AutoPiBindings bindings = null,
            EntityQuery? trackedMappingTargets = null)
        {
            if (bindings == null)
                using (PiCopyWork.Auto()) bindings = new AutoPiBindings(state, buffers);
            var snapshot = new LoadStartSnapshot(region, buffers, bindings, tracking, trackedMappingTargets);
            if (fullRestoreRegistry is CompiledRegistryView registry)
                snapshot._registeredMatches = snapshot.CaptureRegisteredMatches(manager, in registry, singletonOnly: false, entireRegion);
            return snapshot;
        }

        internal void IndexCapturedInputs(bool retainForApply = false)
        {
            IndexRegion();
            IndexRegisteredMatches();
            AutoBindings.IndexRecords(retainForApply);
        }

        internal IndexLoadRegionJob? PrepareRegionIndex()
        {
            if (_region.IsCreated || Region.Length < ParallelRegionThreshold) return null;
            return AllocateRegionIndex();
        }

        private IndexLoadRegionJob AllocateRegionIndex()
        {
            _region = _buffers.OwnNative(new NativeParallelHashSet<Entity>(Region.Length, Allocator.Persistent));
            return new IndexLoadRegionJob { Region = Region, Index = _region };
        }

        private void IndexRegion(bool runOnMainThread = false)
        {
            if (_region.IsCreated) return;
            using var timing = RegionIndexWork.Auto();
            var job = AllocateRegionIndex();
            if (Region.Length == 0) return;
            if (runOnMainThread) job.Run();
            else job.Execute();
        }

        private void IndexRegisteredMatches()
        {
            if (_allRegionEntitiesRegistered)
            {
                IndexRegion();
                _registeredMatches = _region.AsReadOnly();
                return;
            }
            if (_candidateStorage == null) return;
            IndexRegion();
            var matches = _buffers.OwnNative(new NativeParallelHashSet<Entity>(_candidateCount, Allocator.Persistent));
            CollectCapturedMatches(matches, runOnMainThread: false);
            _registeredMatches = matches.AsReadOnly();
        }

        private void CollectCapturedMatches(NativeParallelHashSet<Entity> matches, bool runOnMainThread)
        {
            foreach (var candidates in _registrationCandidates)
            {
                var job = new CollectRegionMatchesJob { Candidates = candidates, Region = _region.AsReadOnly(), Matches = matches };
                if (runOnMainThread) job.Run();
                else job.Execute();
            }
            _candidateStorage.Dispose();
            _candidateStorage = null;
            _registrationCandidates = default;
            _candidateCount = 0;
        }

        private NativeParallelHashSet<Entity>.ReadOnly CaptureRegisteredMatches(EntityManager manager,
            in CompiledRegistryView registry, bool singletonOnly, EntityQuery? entireRegion = null)
        {
            using var timing = RegisteredMatchWork.Auto();
            int regionCount = Region.Length;
            NativeParallelHashSet<Entity> matches = default;
            if (regionCount == 0) return EmptyMatches();
            if (!singletonOnly && entireRegion is EntityQuery eligible && registry.TypeCount > 0)
            {
                var type = registry.Types[0];
                if ((type.Flags & TypeFlags.HasFilter) == 0 &&
                    (type.Kind == TypeKind.Component || type.Kind == TypeKind.Buffer) &&
                    EcsQueries.AllChunksHaveType(manager, eligible, EcsTypes.ReadOnlyComponent(type.TypeIndex)))
                {
                    _allRegionEntitiesRegistered = true;
                    return default;
                }
            }
            foreach (var type in registry.Types)
            {
                if (singletonOnly && !type.RestoreToExistingSingleton) continue;
                if (!RegisteredTypeQueries.TryCreate(manager, in registry, in type, requireType: true, out var query,
                    out var targetPresenceCheck))
                    continue;
                using (query)
                {
                    if (!singletonOnly && !matches.IsCreated && !targetPresenceCheck.HasValue)
                    {
                        int count = EcsQueries.CountMatchingEntities(query);
                        if (count == 0) continue;
                        if (count <= regionCount - _candidateCount)
                        {
                            _candidateStorage ??= _buffers.Own(new BufferScope());
                            _registrationCandidates ??= new List<NativeArray<Entity>>();
                            var captured = _candidateStorage.OwnNative(EcsQueries.ReadLoadRegion(manager, query, Allocator.Persistent));
                            _registrationCandidates.Add(captured);
                            _candidateCount += captured.Length;
                            continue;
                        }
                    }
                    using var candidates = EcsQueries.ReadLoadRegion(manager, query,
                        targetPresenceCheck.HasValue ? Allocator.Temp : Allocator.TempJob);
                    if (candidates.Length == 0) continue;
                    if (!matches.IsCreated)
                    {
                        IndexRegion(runOnMainThread: true);
                        matches = _buffers.OwnNative(new NativeParallelHashSet<Entity>(regionCount, Allocator.Persistent));
                        if (!singletonOnly && _candidateStorage != null)
                            CollectCapturedMatches(matches, runOnMainThread: true);
                    }
                    if (targetPresenceCheck is ComponentType target)
                    {
                        foreach (var entity in candidates)
                            if (_region.Contains(entity) && EcsStructural.HasLoadType(manager, entity, target))
                                matches.Add(entity);
                    }
                    else
                        new CollectRegionMatchesJob { Candidates = candidates, Region = _region.AsReadOnly(), Matches = matches }.Run();
                    if (matches.Count() == regionCount) break;
                }
            }
            if (matches.IsCreated) return matches.AsReadOnly();
            return !singletonOnly && _candidateStorage != null ? default : EmptyMatches();
        }

        private NativeParallelHashSet<Entity>.ReadOnly EmptyMatches() =>
            _buffers.OwnNative(new NativeParallelHashSet<Entity>(0, Allocator.Persistent)).AsReadOnly();

        internal NativeParallelHashSet<Entity>.ReadOnly RegionIndex()
        {
            IndexRegion();
            return _region.AsReadOnly();
        }

        internal bool Contains(Entity entity)
        {
            IndexRegion();
            return _region.Contains(entity);
        }

        internal bool MatchesAutoBinding(in PiStateRecord current) => AutoBindings.Matches(in current);
    }
}
