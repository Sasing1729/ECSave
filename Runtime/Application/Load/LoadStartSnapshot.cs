using ECSave.Application.Execution;
using ECSave.Application.Registry;
using ECSave.Application.Tracking;
using ECSave.Dod.Store;
using ECSave.EcsGateway.Managed;
using Unity.Collections;
using Unity.Entities;

namespace ECSave.Application.Load
{
    /// <summary>Read-only inputs captured on the main thread before Load starts waiting.</summary>
    internal sealed class LoadStartSnapshot
    {
        private readonly BufferScope _buffers;
        private NativeParallelHashSet<Entity> _region;
        internal AutoPiBindings AutoBindings { get; }

        internal NativeArray<Entity>.ReadOnly Region { get; }
        internal LoadTrackingProjection Tracking { get; }
        internal NativeParallelHashSet<Entity>.ReadOnly RegisteredMatches { get; private set; }
        internal NativeParallelHashSet<Entity>.ReadOnly SingletonMatches { get; private set; }

        private LoadStartSnapshot(NativeArray<Entity>.ReadOnly region, BufferScope buffers,
            AutoPiBindings autoBindings, LoadTrackingProjection tracking)
        {
            Region = region;
            _buffers = buffers;
            AutoBindings = autoBindings;
            Tracking = tracking;
        }

        internal static LoadStartSnapshot Capture(EntityManager manager, PiStateManager state, BufferScope buffers,
            in RestoreRegion region, in CompiledRegistryView registry, LoadTrackingProjection tracking = null)
        {
            var match = region.Match;
            CompiledRegistryView? fullRestoreRegistry = region.DeletePolicy == DeletePolicy.FullRestore ? registry : null;
            LoadStartSnapshot result;
            if (match.IsEmpty)
                result = Capture(manager, state, buffers, tracking: tracking, fullRestoreRegistry: fullRestoreRegistry);
            else if (!RegisteredTypeQueries.TryCreateSelection(manager, in match, out var query))
                result = CaptureRegion(manager, state, buffers, buffers.AllocateArray<Entity>(0).AsReadOnly(), tracking, fullRestoreRegistry);
            else using (query) result = Capture(manager, state, buffers, query, tracking, fullRestoreRegistry);

            if (region.DeletePolicy != DeletePolicy.Merge)
            {
                foreach (var type in registry.Types)
                {
                    if (!type.RestoreToExistingSingleton) continue;
                    result.IndexRegion();
                    result.SingletonMatches = CaptureRegisteredMatches(manager, in registry, result._region, buffers, singletonOnly: true);
                    break;
                }
            }
            return result;
        }

        internal static LoadStartSnapshot Capture(EntityManager manager, PiStateManager state, BufferScope buffers,
            EntityQuery? regionQuery = null, LoadTrackingProjection tracking = null,
            CompiledRegistryView? fullRestoreRegistry = null)
        {
            using var eligible = EcsQueries.CreateLoadMappingTargets(manager);
            if (regionQuery is not EntityQuery filter)
            {
                var captured = buffers.OwnNative(EcsQueries.ReadLoadRegion(manager, eligible, Allocator.Persistent));
                return CaptureRegion(manager, state, buffers, captured.AsReadOnly(), tracking, fullRestoreRegistry);
            }

            using var candidates = EcsQueries.ReadLoadRegion(manager, filter);
            var region = buffers.AllocateList<Entity>(candidates.Length);
            foreach (var entity in candidates)
                if (EcsQueries.MatchesArchetype(eligible, entity)) region.AddNoResize(entity);
            return CaptureRegion(manager, state, buffers, region.AsArray().AsReadOnly(), tracking, fullRestoreRegistry);
        }

        private static LoadStartSnapshot CaptureRegion(EntityManager manager, PiStateManager state, BufferScope buffers,
            NativeArray<Entity>.ReadOnly region, LoadTrackingProjection tracking,
            CompiledRegistryView? fullRestoreRegistry)
        {
            var snapshot = new LoadStartSnapshot(region, buffers, new AutoPiBindings(state, buffers), tracking);
            if (fullRestoreRegistry is CompiledRegistryView registry)
            {
                snapshot.IndexRegion();
                snapshot.RegisteredMatches = CaptureRegisteredMatches(manager, in registry, snapshot._region, buffers);
            }
            return snapshot;
        }

        internal void IndexCapturedInputs()
        {
            IndexRegion();
            AutoBindings.IndexRecords();
        }

        private void IndexRegion()
        {
            if (_region.IsCreated) return;
            _region = _buffers.OwnNative(new NativeParallelHashSet<Entity>(Region.Length, Allocator.Persistent));
            foreach (var entity in Region) _region.Add(entity);
        }

        private static NativeParallelHashSet<Entity>.ReadOnly CaptureRegisteredMatches(EntityManager manager,
            in CompiledRegistryView registry, NativeParallelHashSet<Entity> region, BufferScope buffers, bool singletonOnly = false)
        {
            int regionCount = region.Count();
            var matches = buffers.OwnNative(new NativeParallelHashSet<Entity>(regionCount, Allocator.Persistent));
            if (regionCount == 0) return matches.AsReadOnly();
            foreach (var type in registry.Types)
            {
                if (singletonOnly && !type.RestoreToExistingSingleton) continue;
                if (!RegisteredTypeQueries.TryCreate(manager, in registry, in type, requireType: true, out var query,
                    out var targetPresenceCheck))
                    continue;
                using (query)
                {
                    using var candidates = EcsQueries.ReadLoadRegion(manager, query);
                    foreach (var entity in candidates)
                        if (region.Contains(entity) &&
                            (targetPresenceCheck is not ComponentType target || EcsStructural.HasLoadType(manager, entity, target)))
                            matches.Add(entity);
                    if (matches.Count() == regionCount) break;
                }
            }
            return matches.AsReadOnly();
        }

        internal bool Contains(Entity entity)
        {
            IndexRegion();
            return _region.Contains(entity);
        }

        internal bool MatchesAutoBinding(in PiStateRecord current) => AutoBindings.Matches(in current);
    }
}
