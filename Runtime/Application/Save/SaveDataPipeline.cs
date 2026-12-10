using System.Collections.Generic;
using ECSave.Application.Pipeline;
using ECSave.Application.Tracking;
using ECSave.Registration;
using Unity.Entities;

namespace ECSave.Application.Save
{
    internal static class SaveDataPipeline
    {
        internal static PipelineBuilder<PiStateManager, PreparedSaveBytes> Create(World world, ushort gameDataVersion,
            byte[] worldIdentity, IReadOnlyList<EntityMatch> selections, IReadOnlyList<IKernelScheduler> schedulers,
            bool compressionEnabled)
        {
            return Pipeline.Pipeline.Begin(new CaptureSaveSnapshotStage(world, selections, schedulers))
                .Then(new BuildSaveEntityTableStage())
                .Then(Encode(gameDataVersion, worldIdentity, schedulers, compressionEnabled));
        }

        internal static IStage<IndexedSaveSnapshot, PreparedSaveBytes> Encode(ushort gameDataVersion,
            byte[] worldIdentity, IReadOnlyList<IKernelScheduler> schedulers, bool compressionEnabled)
        {
            return Pipeline.Pipeline.Begin(new EncodeSaveSectionsStage(gameDataVersion, worldIdentity, schedulers))
                .Then(new AssembleSaveDataStage())
                .Then(new CompressSaveDataStage(compressionEnabled));
        }
    }
}
