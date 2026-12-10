using ECSave.Codec;
using ECSave.Codec.Store;
using Unity.Collections;

namespace ECSave.Dod.Store
{
    /// <summary>BufferScope-owned input and output for preparing A6 values.</summary>
    internal struct GroupedValueDecodeContext
    {
        public DecodeSectionView Source;
        public TypeDescriptor Type;
        public NativeArray<byte> Destination;
        public FixedValueRepairPolicy RepairMode;
        public RepairWriter Repairs;
        public ErrorWriter Errors;
    }
}
