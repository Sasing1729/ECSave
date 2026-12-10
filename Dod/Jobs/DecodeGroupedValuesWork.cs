using System;
using ECSave.Codec;
using ECSave.Dod.Store;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;

namespace ECSave.Dod.Jobs
{
    /// <summary>Decodes shared values or chunk group values into staging before World changes.</summary>
    internal unsafe struct DecodeGroupedValuesWork
    {
        [ReadOnly] private NativeArray<byte> _source;
        [WriteOnly] private NativeArray<byte> _destination;
        private int _sourceOffset;
        private bool _hasSourceValues;
        private int _count;
        private int _typeIndex;
        private FixedValueRepairPolicy _repairMode;
        private RepairWriter _repairs;
        private ErrorWriter _errors;

        internal static bool TryPrepare(in SectionWorkArguments args, TypeKind expectedKind, out DecodeGroupedValuesWork work)
        {
            work = default;
            if (args.Context == null)
                throw new ArgumentException("A GroupedValueDecodeContext is required.", nameof(args));
            if (expectedKind != TypeKind.SharedComponent && expectedKind != TypeKind.ChunkComponent)
                throw new ArgumentOutOfRangeException(nameof(expectedKind));

            ref readonly var context = ref *(GroupedValueDecodeContext*)args.Context;
            var type = context.Type;
            var section = context.Source.Section;
            bool isShared = expectedKind == TypeKind.SharedComponent;
            var sectionKind = isShared ? SectionKind.SharedComponent : SectionKind.ChunkComponent;

            if (type.TypeIndex != args.TypeIndex || type.Kind != expectedKind ||
                section.Kind != (ushort)sectionKind ||
                type.ElementSize < 0 || type.ElementSize != section.ElementSize || type.RuntimeSize < 0 ||
                (type.RuntimeSize == 0 && type.ElementSize != 0) ||
                !context.Source.TryGetGroupedValueCount(out int count) || args.Count != count)
                throw new ArgumentException("The decode context does not describe that grouped value table.", nameof(args));

            if (count == 0 || type.RuntimeSize == 0) return false;
            if (!context.Destination.IsCreated || (long)count * type.RuntimeSize > context.Destination.Length)
                throw new ArgumentException("The destination is too small for the decoded values.", nameof(args));

            work = new DecodeGroupedValuesWork
            {
                _source = context.Source.Bytes,
                _sourceOffset = section.ValuesOffset,
                _hasSourceValues = type.ElementSize != 0,
                _destination = context.Destination,
                _count = args.Count,
                _typeIndex = args.TypeIndex,
                _repairMode = context.RepairMode,
                _repairs = context.Repairs,
                _errors = context.Errors,
            };
            return true;
        }

        internal void Execute<TKernel>() where TKernel : struct, ISectionKernel
        {
            var args = new KernelDecodeArgs
            {
                Source = _hasSourceValues
                    ? (byte*)NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(_source) + _sourceOffset
                    : null,
                Destination = (byte*)NativeArrayUnsafeUtility.GetUnsafePtr(_destination),
                Count = _count,
                TypeIndex = _typeIndex,
                Repair = _repairMode,
                Repairs = _repairs,
            };
            var kernel = default(TKernel);
            kernel.Decode(in args, ref _errors);
        }
    }
}
