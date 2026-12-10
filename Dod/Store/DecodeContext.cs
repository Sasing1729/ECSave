using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using ECSave;
using ECSave.Dod;
using ECSave.Dod.Validation;
using ECSave.EcsGateway.Managed;
using ECSave.EcsGateway.Unmanaged;
using ECSave.Codec;
using ECSave.Codec.Store;

namespace ECSave.Dod.Store
{
    /// <summary>
    /// Per-load data passed through SectionWorkArguments.Context while scheduling a generated decoder.
    /// Bytes point at either validated SaveData or a Migration-produced section with the same
    /// payload layout; BufferScope keeps all referenced storage alive until the jobs complete.
    /// </summary>
    internal unsafe struct DecodeContext
    {
        public EcsApplyContext Ecs;

        public DecodeSectionView Source;
        public TypeDescriptor Type;
        public NativeArray<EntityRefDescriptor>.ReadOnly References;
        public UnsafeHashMap<Entity, int>.ReadOnly TargetEntityIndices;
        public EntityRefTable ReferenceTargets;

        public FixedValueRepairPolicy RepairMode;
        public RepairWriter Repairs;
        public ErrorWriter Errors;
        public EntityRefWarningWriter ReferenceWarnings;

    }
}
