using ECSave.Codec;
using ECSave.Dod.Store;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;

namespace ECSave.Dod.Jobs
{
    [BurstCompile]
    internal struct ResolveExistsJob : IJobParallelFor
    {
        internal NativeArray<PiStateRecord> States;
        [ReadOnly] internal NativeArray<PiSlotObservation> Observations;
        internal ErrorWriter Errors;

        public void Execute(int index)
        {
            var state = States[index];
            var observation = (uint)state.Slot < (uint)Observations.Length ? Observations[state.Slot] : PiSlotObservation.Missing;
            if (TryResolve(ref state, observation, index, Errors)) States[index] = state;
        }

        internal static bool TryResolve(ref PiStateRecord state, PiSlotObservation observation, int index, ErrorWriter errors)
        {
            if (!state.Exists && (state.Flags & PiFlags.Destroyed) != 0) return false;
            if (!state.Exists || observation == PiSlotObservation.Missing)
            {
                errors.Push(StoredErrorCode.MissingNotification, itemIndex: index);
                return false;
            }
            if (observation == PiSlotObservation.Alive) return false;

            byte flags = (byte)((state.Flags & ~(PiFlags.Exists | PiFlags.Tracked)) | PiFlags.Destroyed);
            state = new PiStateRecord(state.Id, state.Entity, state.Slot, state.Generation, flags);
            return true;
        }
    }

    [BurstCompile]
    internal struct CopyResolvedDensePiStatesJob : IJobParallelFor
    {
        [ReadOnly] internal PiStateSlots Slots;
        [ReadOnly] internal NativeArray<PiSlotObservation> Observations;
        [WriteOnly] internal NativeArray<PiStateRecord> States;
        internal ErrorWriter Errors;

        public void Execute(int slot)
        {
            var state = Slots.Read(slot, Slots.Keys[slot]);
            ResolveExistsJob.TryResolve(ref state, Observations[slot], slot, Errors);
            States[slot] = state;
        }
    }
}
