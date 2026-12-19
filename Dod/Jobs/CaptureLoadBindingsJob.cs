using ECSave.Dod.Store;
using ECSave.Dod.Validation;
using ECSave.EcsGateway.Unmanaged;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using Unity.Jobs;
using Unity.Profiling;

[assembly: RegisterGenericJobType(typeof(ChunkJob<ECSave.Dod.Jobs.CaptureLoadBindingsJob>))]

namespace ECSave.Dod.Jobs
{
    internal enum BindingObservation : byte { Missing, Captured, Review, Verified }

    internal struct CaptureLoadBindingsJob : IChunkProcessor
    {
        internal ProfilerMarker ChunkWork;
        internal bool CaptureBySlot;
        internal bool VerifyOriginal;
        [ReadOnly] internal ComponentTypeHandle<ECSaveTracked> Markers;
        [ReadOnly] internal NativeParallelHashMap<StoredPersistentId, int> SavedRows;
        [ReadOnly] internal MappingSlotLookup Slots;
        // A PI has one slot, and only its matching entity and generation can write the unique saved row.
        [NativeDisableParallelForRestriction] internal NativeArray<PiStateRecord> Observed;
        [NativeDisableParallelForRestriction] internal NativeArray<BindingObservation> Status;

        public void Process(in ChunkView chunk, int chunkIndex)
        {
            using var timing = ChunkWork.Auto();
            var entities = chunk.Entities;
            var markers = chunk.GetTrackingMarkers(ref Markers);
            var rows = chunk.Rows();
            while (rows.MoveNext())
            {
                int row = rows.Current;
                var marker = markers[row];
                if (!Slots.TryRead(entities[row], marker.Slot, marker.Generation, out var binding)) continue;
                int index = marker.Slot;
                if (CaptureBySlot ? (uint)index >= (uint)Observed.Length : !SavedRows.TryGetValue(binding.Id, out index)) continue;
                if (VerifyOriginal)
                {
                    var expected = Observed[index];
                    if (binding.Exists && expected.Id == binding.Id && new OriginalBinding(expected).Matches(binding))
                    {
                        Status[index] = BindingObservation.Verified;
                        continue;
                    }
                }
                Observed[index] = binding;
                Status[index] = BindingObservation.Captured;
            }
        }
    }

    [BurstCompile]
    internal struct IndexDenseBindingsJob : IJobParallelFor
    {
        internal const int RowsPerBatch = 256;
        [ReadOnly] internal NativeArray<StoredErrorCode> Error;
        [ReadOnly] internal NativeArray<SavedEntityRecord>.ReadOnly Saved;
        [ReadOnly] internal NativeArray<StoredPersistentId>.ReadOnly Ids;
        [ReadOnly] internal NativeArray<Entity>.ReadOnly Entities;
        [ReadOnly] internal NativeArray<uint>.ReadOnly Generations;
        [ReadOnly] internal NativeArray<byte>.ReadOnly Flags;
        [ReadOnly] internal NativeParallelHashSet<Entity>.ReadOnly Region;
        // Live slot IDs are unique and validation guarantees strictly ordered saved IDs.
        [NativeDisableParallelForRestriction] internal NativeArray<PiStateRecord> OriginalByRow;
        [NativeDisableParallelForRestriction] internal NativeArray<PiStateRecord> Observed;
        [NativeDisableParallelForRestriction] internal NativeArray<Entity> Targets;
        [NativeDisableParallelForRestriction] internal NativeArray<MappingState> States;
        internal NativeArray<byte> Complete;

        public void Execute(int batch)
        {
            if (Error[0] != default) return;
            int start = batch * RowsPerBatch;
            int end = start + System.Math.Min(RowsPerBatch, Ids.Length - start);
            int hint = start;
            for (int slot = start; slot < end; slot++)
            {
                var id = Ids[slot];
                if (id.Kind != StoredPersistentIdKind.AutoAssigned || (Flags[slot] & PiFlags.Exists) == 0 ||
                    !Region.Contains(Entities[slot])) return;
                int row = (uint)hint < (uint)Saved.Length && Saved[hint].Id == id ? hint : FindRow(id);
                if (row < 0) return;
                hint = row + 1;
                OriginalByRow[row] = new PiStateRecord(id, Entities[slot], slot, Generations[slot], Flags[slot]);
                Observed[slot] = new PiStateRecord(id, Entities[slot], slot, Generations[slot], 0);
                Targets[row] = Entities[slot];
                States[row] = MappingState.Mapped;
            }
            Complete[batch] = 1;
        }

        private int FindRow(StoredPersistentId id)
        {
            int left = 0, right = Saved.Length - 1;
            while (left <= right)
            {
                int middle = left + ((right - left) >> 1);
                int order = Saved[middle].Id.CompareTo(id);
                if (order == 0) return middle;
                if (order < 0) left = middle + 1;
                else right = middle - 1;
            }
            return -1;
        }
    }

    [BurstCompile]
    internal struct VerifyDenseBindingsJob : IJobParallelFor
    {
        internal ProfilerMarker BatchWork;
        [ReadOnly] internal NativeArray<PiStateRecord> Observed;
        [ReadOnly] internal MappingSlotLookup Slots;
        // Each batch owns a disjoint range of slots.
        [NativeDisableParallelForRestriction] internal NativeArray<BindingObservation> Status;
        internal NativeArray<byte> Complete;

        public void Execute(int batch)
        {
            using var timing = BatchWork.Auto();
            int start = batch * IndexDenseBindingsJob.RowsPerBatch;
            int end = start + System.Math.Min(IndexDenseBindingsJob.RowsPerBatch, Observed.Length - start);
            byte complete = 1;
            for (int slot = start; slot < end; slot++)
            {
                if (Status[slot] == BindingObservation.Verified) continue;
                complete = 0;
                if (Status[slot] == BindingObservation.Missing && Slots.HasLiveBinding(Observed[slot].Id))
                    Status[slot] = BindingObservation.Review;
            }
            Complete[batch] = complete;
        }
    }

    [BurstCompile]
    internal struct CheckUnobservedBindingsJob : IJobParallelForBatch
    {
        internal ProfilerMarker BatchWork;
        internal bool CaptureBySlot;
        [ReadOnly] internal NativeArray<SavedEntityRecord>.ReadOnly Saved;
        [ReadOnly] internal NativeArray<PiStateRecord> Observed;
        [ReadOnly] internal MappingSlotLookup Slots;
        internal NativeArray<BindingObservation> Status;

        public void Execute(int startIndex, int count)
        {
            using var timing = BatchWork.Auto();
            for (int index = startIndex; index < startIndex + count; index++)
            {
                if (Status[index] == BindingObservation.Captured) continue;
                var id = CaptureBySlot ? Observed[index].Id : Saved[index].Id;
                if (id.IsValid && (id.Kind == StoredPersistentIdKind.Derived || Slots.HasLiveBinding(id)))
                    Status[index] = BindingObservation.Review;
            }
        }
    }
}
