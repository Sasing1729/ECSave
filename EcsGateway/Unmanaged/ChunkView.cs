using Unity.Burst.Intrinsics;
using Unity.Collections;
using Unity.Entities;
using Unity.Entities.LowLevel.Unsafe;
using ECSave;

namespace ECSave.EcsGateway.Unmanaged
{
    /// <summary>Read view of one chunk, including the query's per-entity match mask.</summary>
    internal readonly struct ChunkView
    {
        private readonly ArchetypeChunk _chunk;
        private readonly EntityTypeHandle _entityType;

        public int Count => _chunk.Count;
        public bool UseEnabledMask { get; }
        public v128 MatchMask { get; }
        public int MatchedCount
        {
            get
            {
                if (!UseEnabledMask) return Count;
                var rows = Rows();
                var count = 0;
                while (rows.MoveNext()) count++;
                return count;
            }
        }

        public NativeArray<Entity> Entities => _chunk.GetNativeArray(_entityType);

        internal NativeArray<ECSaveTracked> GetTrackingMarkers(ref ComponentTypeHandle<ECSaveTracked> handle) =>
            _chunk.GetNativeArray(ref handle);

        internal bool HasAliveTrackingMarker(ref ComponentTypeHandle<ECSaveAlive> handle) => _chunk.Has(ref handle);

        public bool Has(ref TypeAccess access)
        {
            if (access.Kind == TypeKind.SharedComponent)
                return _chunk.Has(ref access.SharedComponentHandle);
            return _chunk.Has(ref access.ComponentHandle);
        }

        public unsafe void* GetComponentDataPtrRO(ref TypeAccess access) =>
            _chunk.GetComponentDataPtrRO(ref access.ComponentHandle);

        internal NativeArray<byte> GetComponentBytes(ref TypeAccess access, int stride) =>
            _chunk.GetDynamicComponentDataArrayReinterpret<byte>(ref access.ComponentHandle, stride);

        internal unsafe T* GetComponentDataPtrRW<T>(ref ComponentTypeHandle<T> typeHandle)
            where T : unmanaged, IComponentData =>
            (T*)_chunk.GetRequiredComponentDataPtrRW<T>(ref typeHandle);

        internal void ResizeBufferUninitialized(ref DynamicComponentTypeHandle typeHandle,
            int row, int length)
        {
            var accessor = _chunk.GetUntypedBufferAccessor(ref typeHandle);
            accessor.ResizeUninitialized(row, length);
        }

        internal unsafe void* GetBufferDataPtrRW(ref DynamicComponentTypeHandle typeHandle,
            int row, out int length)
        {
            var accessor = _chunk.GetUntypedBufferAccessor(ref typeHandle);
            return accessor.GetUnsafePtrAndLength(row, out length);
        }

        internal void SetEnabled(ref DynamicComponentTypeHandle typeHandle, int row, bool enabled) =>
            _chunk.SetComponentEnabled(ref typeHandle, row, enabled);

        public unsafe void* GetBufferDataPtrRO(ref TypeAccess access, int row, out int length)
        {
            UnsafeUntypedBufferAccessor buffers = _chunk.GetUntypedBufferAccessor(ref access.ComponentHandle);
            return buffers.GetUnsafeReadOnlyPtrAndLength(row, out length);
        }

        public int GetSharedComponentIndex(ref TypeAccess access) =>
            GetSharedComponentIndex(ref access.SharedComponentHandle);

        internal int GetSharedComponentIndex(ref DynamicSharedComponentTypeHandle handle) =>
            _chunk.GetSharedComponentIndex(ref handle);

        internal unsafe void* GetSharedComponentDataPtrRO(ref DynamicSharedComponentTypeHandle handle) =>
            _chunk.GetDynamicSharedComponentDataAddress(ref handle);

        public bool IsEnabled(ref TypeAccess access, int row) =>
            !access.IsEnableable || _chunk.IsComponentEnabled(ref access.ComponentHandle, row);

        internal ChunkEnabledStates GetEnabledStates(ref TypeAccess access) =>
            new ChunkEnabledStates(_chunk.GetEnabledMask(ref access.ComponentHandle));

        /// <summary>Reads a chunk component as a value copy; Entities exposes no read-only raw pointer for it.</summary>
        public T GetChunkComponentData<T>(ref ComponentTypeHandle<T> typeHandle) where T : struct =>
            _chunk.GetChunkComponentData(ref typeHandle);

        internal ChunkView(in ArchetypeChunk chunk, EntityTypeHandle entityType,
            bool useEnabledMask, in v128 matchMask)
        {
            _chunk = chunk;
            _entityType = entityType;
            UseEnabledMask = useEnabledMask;
            // IJobChunk leaves the mask undefined when useEnabledMask is false.
            MatchMask = useEnabledMask ? matchMask : default;
        }

        public RowEnumerator Rows() => new RowEnumerator(Count, UseEnabledMask, MatchMask);
    }

    internal readonly struct ChunkEnabledStates
    {
        private readonly EnabledMask _mask;

        internal ChunkEnabledStates(EnabledMask mask) => _mask = mask;

        internal bool this[int row] => _mask[row];
    }

    /// <summary>Allocation-free enumeration of rows matched by the scheduled EntityQuery.</summary>
    internal struct RowEnumerator
    {
        private ChunkEntityEnumerator _enumerator;
        public int Current { get; private set; }

        internal RowEnumerator(int count, bool useEnabledMask, in v128 matchMask)
        {
            _enumerator = new ChunkEntityEnumerator(useEnabledMask, matchMask, count);
            Current = -1;
        }

        public bool MoveNext()
        {
            if (!_enumerator.NextEntityIndex(out var index))
            {
                Current = -1;
                return false;
            }
            Current = index;
            return true;
        }
    }
}
