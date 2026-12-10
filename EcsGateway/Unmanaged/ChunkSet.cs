using Unity.Collections;
using Unity.Entities;

namespace ECSave.EcsGateway.Unmanaged
{
    /// <summary>Temporary view over the chunks selected by a World-specific query.</summary>
    internal struct ChunkSet : System.IDisposable
    {
        private NativeArray<ArchetypeChunk> _chunks;

        internal ChunkSet(NativeArray<ArchetypeChunk> chunks) { _chunks = chunks; }
        public int Length => _chunks.Length;
        public ArchetypeChunk this[int index] => _chunks[index];
        public void Dispose()
        {
            if (_chunks.IsCreated) _chunks.Dispose();
            _chunks = default;
        }
    }
}
