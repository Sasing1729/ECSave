using ECSave.Dod.Store;
using Unity.Burst;
using Unity.Collections;
using Unity.Entities;

namespace ECSave
{
    public readonly struct SnapshotReader
    {
        [ReadOnly] private readonly ScheduledValueSnapshot _output;
        private readonly NativeArray<PersistentIdSnapshotEntry>.ReadOnly _piStates;
        private readonly NativeHashMap<long, int>.ReadOnly _slotsByType;
        private readonly SnapshotCapturePublication _publication;

        internal SnapshotReader(ScheduledValueSnapshot output, NativeArray<PersistentIdSnapshotEntry>.ReadOnly piStates,
            NativeHashMap<long, int>.ReadOnly slotsByType, SnapshotCapturePublication publication)
        {
            _output = output;
            _piStates = piStates;
            _slotsByType = slotsByType;
            _publication = publication;
        }

        public SnapshotCaptureResult GetCaptureResult() => new SnapshotCaptureResult(_publication.GetResult());

        public PersistentIdSnapshot GetPersistentIdStates() => new PersistentIdSnapshot(_piStates);

        public int GetCount<T>() where T : unmanaged => GetEntities<T>().Length;

        public NativeArray<Entity>.ReadOnly GetEntities<T>() where T : unmanaged
        {
            if (!TryGetLayout<T>(out var layout)) return default;
            if (layout.Kind == TypeKind.ChunkComponent)
                return layout.ChunkEntityCount == 0 ? default :
                    _output.ChunkEntities.AsArray().GetSubArray(layout.ChunkEntityOffset, layout.ChunkEntityCount).AsReadOnly();
            return layout.EntityCount == 0 ? default :
                _output.Entities.AsArray().GetSubArray(layout.EntityOffset, layout.EntityCount).AsReadOnly();
        }

        public NativeArray<T>.ReadOnly GetComponents<T>() where T : unmanaged, IComponentData =>
            TryGetLayout<T>(out var layout) && layout.Kind == TypeKind.Component ? ReadValues<T>(layout) : default;

        public SnapshotBuffers<T> GetBuffers<T>() where T : unmanaged, IBufferElementData =>
            TryGetLayout<T>(out var layout) ? SnapshotBuffers<T>.FromSnapshot(_output.AsSnapshotData(), layout) : default;

        public SnapshotSharedIndices GetSharedComponentIndices<T>() where T : unmanaged, ISharedComponentData =>
            TryGetLayout<T>(out var layout) ? SnapshotSharedIndices.FromSnapshot(_output.AsSnapshotData(), layout) : default;

        public SnapshotChunkComponents<T> GetChunkComponents<T>() where T : unmanaged, IComponentData =>
            TryGetLayout<T>(out var layout) ? SnapshotChunkComponents<T>.FromSnapshot(_output.AsSnapshotData(), layout) : default;

        public NativeArray<bool>.ReadOnly GetEnableStates<T>() where T : unmanaged =>
            TryGetLayout<T>(out var layout) && layout.EnableStateCount != 0
                ? _output.EnableStates.AsArray().GetSubArray(layout.EnableStateOffset, layout.EnableStateCount).AsReadOnly()
                : default;

        internal NativeArray<T>.ReadOnly GetSharedValues<T>() where T : unmanaged, ISharedComponentData =>
            TryGetLayout<T>(out var layout) && layout.Kind == TypeKind.SharedComponent ? ReadValues<T>(layout) : default;

        private bool TryGetLayout<T>(out TypeSnapshot layout) where T : unmanaged
        {
            layout = default;
            if (GetCaptureResult().Status != SnapshotCaptureStatus.Succeeded ||
                !_slotsByType.TryGetValue(BurstRuntime.GetHashCode64<T>(), out int slot))
                return false;
            layout = _output.Types[slot];
            return true;
        }

        private NativeArray<T>.ReadOnly ReadValues<T>(in TypeSnapshot layout) where T : unmanaged =>
            layout.ValueByteLength == 0 ? default :
                _output.Values.AsArray().GetSubArray(layout.ValueByteOffset, layout.ValueByteLength)
                    .Reinterpret<T>(sizeof(byte)).AsReadOnly();
    }
}
