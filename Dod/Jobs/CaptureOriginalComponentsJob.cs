using ECSave.EcsGateway.Unmanaged;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using Unity.Jobs;

[assembly: RegisterGenericJobType(typeof(ChunkJob<ECSave.Dod.Jobs.CaptureOriginalComponentsJob>))]

namespace ECSave.Dod.Jobs
{
    internal struct CaptureOriginalComponentsJob : IChunkProcessor
    {
        [ReadOnly] internal UnsafeHashMap<Entity, int>.ReadOnly Destinations;
        internal TypeAccess Access;
        internal int Stride;
        [NativeDisableParallelForRestriction] internal NativeArray<byte> Values;
        [NativeDisableParallelForRestriction] internal NativeArray<byte> States;
        [NativeDisableParallelForRestriction] internal NativeArray<Entity> OriginalTargets;

        internal const byte Disabled = 1;
        internal const byte Enabled = 2;

        public void Process(in ChunkView chunk, int chunkIndex)
        {
            var entities = chunk.Entities;
            var source = chunk.GetComponentBytes(ref Access, Stride);
            var rows = chunk.Rows();
            while (rows.MoveNext())
            {
                int row = rows.Current;
                if (!Destinations.TryGetValue(entities[row], out int index)) continue;
                OriginalTargets[index] = entities[row];
                NativeArray<byte>.Copy(source, row * Stride, Values, index * Stride, Stride);
                States[index] = chunk.IsEnabled(ref Access, row) ? Enabled : Disabled;
            }
        }
    }
}
