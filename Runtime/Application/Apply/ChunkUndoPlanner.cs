using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using ECSave.Application.Execution;
using ECSave.Dod.Store;
using ECSave.EcsGateway.Managed;
using ECSave.Registration;
using Unity.Entities;

namespace ECSave.Application.Apply
{
    /// <summary>Installed before A1 so original Chunk values are restored after all structural undo.</summary>
    internal sealed class RestoreOriginalChunkValuesStep : IApplyStep
    {
        private readonly IReadOnlyList<ChunkValueApply> _original;

        internal RestoreOriginalChunkValuesStep(IReadOnlyList<ChunkValueApply> original) => _original = original;

        public StepResult Apply(ApplyContext context) => StepResult.Success;

        public void Undo(ApplyContext context)
        {
            System.Exception firstFailure = null;
            for (int i = _original.Count - 1; i >= 0; i--)
            {
                var plan = _original[i];
                try
                {
                    if (plan.Apply(context.Manager, in context.Section, default, context.Diagnostics, undo: true))
                        plan.ReportRollbackLimit(context.Diagnostics);
                }
                catch (System.Exception error) { firstFailure ??= error; }
            }
            if (firstFailure != null) ExceptionDispatchInfo.Capture(firstFailure).Throw();
        }
    }

    /// <summary>Prepares the original Chunk Component values before the Load mutates the World.</summary>
    internal static class ChunkUndoPlanner
    {
        internal static ChunkValueApply Capture(EntityManager manager, in ApplyPlan plan, string typeName,
            int typeIndex, int stride, IChunkValueReader reader, IGroupedValueWriter writer, BufferScope buffers)
        {
            var handle = EcsTypes.GetChunkPresenceHandle(manager, typeIndex);
            var visited = new HashSet<ArchetypeChunk>();
            var chunks = new List<ArchetypeChunk>();
            int memberCount = 0;
            foreach (var entry in plan.Entries)
            {
                if (entry.Action != PlanAction.Update) continue;
                var chunk = EcsStructural.GetApplyChunk(manager, entry.Target);
                if (!visited.Add(chunk) || !EcsStructural.HasChunkType(chunk, ref handle)) continue;
                chunks.Add(chunk);
                memberCount = checked(memberCount + EcsQueries.CountChunkEntities(chunk));
            }

            var backup = ChunkValueApply.ReserveBackup(typeName, writer, reader, typeIndex, stride,
                chunks.Count, memberCount, buffers);
            foreach (var chunk in chunks) backup.Record(manager, chunk);
            return backup.UndoPlan;
        }

        internal static ChunkValueApply.ChunkBackup ReserveDestinationBackup(string typeName, int typeIndex,
            int stride, int targetCount, IChunkValueReader reader, IGroupedValueWriter writer, BufferScope buffers)
        {
            // Each target can lead to one destination. Each destination can hold a full chunk.
            int maxMembers = checked(targetCount * EcsTypes.MaximumChunkCapacity);
            return ChunkValueApply.ReserveBackup(typeName, writer, reader, typeIndex, stride, targetCount,
                maxMembers, buffers);
        }
    }
}
