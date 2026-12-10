using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using ECSave.Dod.Store;
using ECSave.Codec.Store;

namespace ECSave.Dod
{
    /// <summary>Resolves the temporary uint values in a decoded row before the row is written to World.</summary>
    internal static unsafe class EntityReferencePatcher
    {
        public static bool PatchRow(byte* row, in TypeDescriptor type,
            NativeArray<EntityRefDescriptor>.ReadOnly references, in EntityRefTable targets,
            int sourceEntityIndex, ref EntityRefWarningWriter warnings)
        {
            int entitySize = UnsafeUtility.SizeOf<Entity>();
            if (row == null || type.RuntimeSize < 0 || type.RefStart < 0 || type.RefCount < 0 ||
                (long)type.RefStart + type.RefCount > references.Length)
                return false;

            for (int ordinal = 0; ordinal < type.RefCount; ordinal++)
            {
                var reference = references[type.RefStart + ordinal];
                int offset = reference.RuntimeOffset;
                if (offset < 0 || (long)offset + entitySize > type.RuntimeSize) return false;

                uint referenceId = 0;
                UnsafeUtility.MemCpy(&referenceId, row + offset, sizeof(uint));
                Entity resolved = Entity.Null;
                if (reference.Declared &&
                    !targets.TryResolve(referenceId, out resolved, out EntityRefFailure failure))
                {
                    if (failure == EntityRefFailure.InvalidEntityIndex) return false;
                    warnings.Push(type.TypeIndex, ordinal, sourceEntityIndex, referenceId, failure);
                }

                UnsafeUtility.MemCpy(row + offset, &resolved, entitySize);
            }
            return true;
        }
    }
}
