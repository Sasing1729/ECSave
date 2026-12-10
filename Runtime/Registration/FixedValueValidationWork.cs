using System;
using ECSave.Codec;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;

namespace ECSave.Registration
{
    public interface IFixedValueStagingScheduler
    {
        JobHandle ScheduleFixedValueValidation(in SectionArgs args, JobHandle dependency);
    }

    internal struct FixedValueValidationContext
    {
        internal NativeArray<byte> Bytes;
        internal int ValuesOffset;
        internal int ElementSize;
        internal FixedTypeRepairMode RepairMode;
        internal ErrorWriter Errors;
        internal RepairWriter Repairs;
    }

    public unsafe struct FixedValueValidationWork
    {
        private NativeArray<byte> _bytes;
        private int _valuesOffset;
        private int _count;
        private int _typeIndex;
        private FixedTypeRepairMode _repairMode;
        private ErrorWriter _errors;
        private RepairWriter _repairs;

        public static FixedValueValidationWork Prepare(in SectionArgs args)
        {
            if (args.Context == null) throw new ArgumentException("A fixed value staging context is required.", nameof(args));
            ref readonly var context = ref *(FixedValueValidationContext*)args.Context;
            if (!context.Bytes.IsCreated || args.Count <= 0 || context.ElementSize <= 0 || context.ValuesOffset < 0 ||
                context.ValuesOffset + (long)args.Count * context.ElementSize > context.Bytes.Length)
                throw new ArgumentException("The fixed value staging range is invalid.", nameof(args));

            return new FixedValueValidationWork
            {
                _bytes = context.Bytes,
                _valuesOffset = context.ValuesOffset,
                _count = args.Count,
                _typeIndex = args.TypeIndex,
                _repairMode = context.RepairMode,
                _errors = context.Errors,
                _repairs = context.Repairs,
            };
        }

        public void ExecuteGenerated<TKernel>() where TKernel : struct, GeneratedCodec.IFixedValueKernel =>
            Execute<GeneratedCodec.FixedValueKernelAdapter<TKernel>>();

        internal void Execute<TKernel>() where TKernel : struct, IFixedValueKernel
        {
            var args = new FixedValueKernelArgs
            {
                Values = (byte*)NativeArrayUnsafeUtility.GetUnsafePtr(_bytes) + _valuesOffset,
                Count = _count,
                TypeIndex = _typeIndex,
                Repair = (FixedValueRepairPolicy)_repairMode,
                Repairs = _repairs,
            };
            var kernel = default(TKernel);
            kernel.ValidateAndNormalizeFixedValues(in args, ref _errors);
        }
    }
}
