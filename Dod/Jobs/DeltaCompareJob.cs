using ECSave.Dod.Store;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;

namespace ECSave.Dod.Jobs
{
    internal struct DeltaValuePair
    {
        internal int BaseRow;
        internal int CurrentRow;
    }

    internal enum DeltaValueChange : byte { Unchanged, Write, Remove }

    [BurstCompile]
    internal unsafe struct DeltaCompareJob : IJobParallelFor
    {
        [ReadOnly] internal NativeArray<DeltaValuePair> Pairs;
        internal NativeArray<RecordedBaseValue>.ReadOnly BaseValues;
        internal NativeArray<RecordedBaseValue>.ReadOnly CurrentValues;
        internal NativeArray<byte>.ReadOnly BaseBytes;
        internal NativeArray<byte>.ReadOnly CurrentBytes;
        [WriteOnly] internal NativeArray<DeltaValueChange> Changes;

        public void Execute(int index)
        {
            var pair = Pairs[index];
            if (pair.BaseRow < 0)
            {
                Changes[index] = pair.CurrentRow < 0 ? DeltaValueChange.Unchanged : DeltaValueChange.Write;
                return;
            }
            if (pair.CurrentRow < 0)
            {
                Changes[index] = DeltaValueChange.Remove;
                return;
            }

            var baseline = BaseValues[pair.BaseRow];
            var current = CurrentValues[pair.CurrentRow];
            bool matches = baseline.EnableState == current.EnableState &&
                baseline.ElementCount == current.ElementCount && baseline.Length == current.Length;
            if (matches && current.Length != 0)
                matches = UnsafeUtility.MemCmp(
                    (byte*)BaseBytes.GetUnsafeReadOnlyPtr() + baseline.Offset,
                    (byte*)CurrentBytes.GetUnsafeReadOnlyPtr() + current.Offset, current.Length) == 0;
            Changes[index] = matches ? DeltaValueChange.Unchanged : DeltaValueChange.Write;
        }
    }
}
