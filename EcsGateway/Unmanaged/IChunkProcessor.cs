namespace ECSave.EcsGateway.Unmanaged
{
    /// <summary>Chunk work invoked by the gateway's IJobChunk adapter.</summary>
    internal interface IChunkProcessor
    {
        void Process(in ChunkView chunk, int chunkIndex);
    }
}
