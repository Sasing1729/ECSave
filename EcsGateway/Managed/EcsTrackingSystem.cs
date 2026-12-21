using System;
using Unity.Entities;
using Unity.Scenes;

namespace ECSave.EcsGateway.Managed
{
    [UpdateInGroup(typeof(SimulationSystemGroup), OrderLast = true)]
    [UpdateAfter(typeof(EndSimulationEntityCommandBufferSystem))]
    internal partial class EcsTrackingSystem : SystemBase
    {
        private ITickHandler _handler;

        internal void SetHandler(ITickHandler handler) { _handler = handler; }

        internal static EcsTrackingSystem AttachToSimulation(World world, ITickHandler handler)
        {
            var tracking = world.GetOrCreateSystemManaged<EcsTrackingSystem>();
            if (tracking._handler != null) throw new InvalidOperationException("This World already has a tracking handler.");

            var simulation = world.GetOrCreateSystemManaged<SimulationSystemGroup>();
            var playback = world.GetOrCreateSystemManaged<EndSimulationEntityCommandBufferSystem>();
            simulation.AddSystemToUpdateList(playback);
            simulation.AddSystemToUpdateList(tracking);
            simulation.SortSystems();

            tracking.SetHandler(handler);
            tracking.Enabled = true;
            return tracking;
        }

        internal void Detach(ITickHandler handler)
        {
            if (!ReferenceEquals(_handler, handler)) return;
            Enabled = false;
            SetHandler(null);
        }

        protected override void OnUpdate() => _handler?.Tick();
    }

    [UpdateInGroup(typeof(InitializationSystemGroup))]
    [UpdateAfter(typeof(SceneSystemGroup))]
    internal partial class BaseStateRecorderSystem : SystemBase
    {
        private IBaseStateTick _handler;

        internal static BaseStateRecorderSystem AttachToInitialization(World world, IBaseStateTick handler)
        {
            var recorder = world.GetOrCreateSystemManaged<BaseStateRecorderSystem>();
            if (recorder._handler != null) throw new InvalidOperationException("This World already has a Base State recorder.");
            var initialization = world.GetOrCreateSystemManaged<InitializationSystemGroup>();
            var streaming = world.GetOrCreateSystemManaged<SceneSystemGroup>();
            initialization.AddSystemToUpdateList(streaming);
            initialization.AddSystemToUpdateList(recorder);
            initialization.SortSystems();
            recorder._handler = handler;
            recorder.Enabled = true;
            return recorder;
        }

        internal void Detach(IBaseStateTick handler)
        {
            if (!ReferenceEquals(_handler, handler)) return;
            _handler = null;
            Enabled = false;
        }

        protected override void OnUpdate() => _handler?.Tick();
    }
}
