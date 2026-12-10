using Unity.Collections;
using Unity.Entities;
using ECSave;
using ECSave.Dod.Store;
using ECSave.Codec;
using ECSave.Codec.Store;

namespace ECSave.Dod.Jobs
{
    /// <summary>Decodes one Component or Buffer Element row, resolves Entity references, then returns it for the World write.</summary>
    internal static unsafe class ApplyRowDecoder
    {
        public static bool DecodeAndResolve<TKernel>(ref TKernel kernel, byte* source, byte* destination,
            in TypeDescriptor type, int sectionRow, int sourceEntityIndex,
            NativeArray<EntityRefDescriptor>.ReadOnly references, in EntityRefTable targets,
            FixedValueRepairPolicy repairMode, ref RepairWriter repairs, ref ErrorWriter errors,
            ref EntityRefWarningWriter warnings)
            where TKernel : struct, ISectionKernel
        {
            if (source == null || destination == null)
            {
                errors.Push(StoredErrorCode.ApplyError, type.TypeIndex, itemIndex: sectionRow);
                return false;
            }

            var args = new KernelDecodeArgs
            {
                Source = source,
                Destination = destination,
                Count = 1,
                TypeIndex = type.TypeIndex,
                // Source and Destination already point at this one row.
                RowOffset = 0,
                Repair = repairMode,
                Repairs = repairs,
            };
            kernel.Decode(in args, ref errors);

            if (EntityReferencePatcher.PatchRow(destination, type, references, targets,
                    sourceEntityIndex, ref warnings))
                return true;

            errors.Push(StoredErrorCode.RefOffsetsMismatch, type.TypeIndex, itemIndex: sectionRow);
            return false;
        }
    }
}
