using System.ComponentModel;
using Unity.Entities;
using Codec = ECSave.Codec;

namespace ECSave.Registration.GeneratedCodec
{
    [EditorBrowsable(EditorBrowsableState.Never)]
    public interface ISectionKernel
    {
        void Encode(in KernelEncodeArgs args, ref ErrorWriter errors);
        void Decode(in KernelDecodeArgs args, ref ErrorWriter errors);
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    public interface IFixedValueKernel
    {
        void ValidateAndNormalizeFixedValues(in FixedValueKernelArgs args, ref ErrorWriter errors);
    }

    public readonly unsafe struct KernelEncodeArgs
    {
        private readonly Codec.KernelEncodeArgs _args;
        internal KernelEncodeArgs(in Codec.KernelEncodeArgs args) => _args = args;
        public byte* Source => _args.Source;
        public byte* Destination => _args.Destination;
        public int Count => _args.Count;
        public int TypeIndex => _args.TypeIndex;
        public int RowOffset => _args.RowOffset;
        public uint ResolveField(int refOrdinal, Entity entity) => _args.Ids.ResolveField(TypeIndex, refOrdinal, entity);
    }

    public readonly unsafe struct KernelDecodeArgs
    {
        private readonly Codec.KernelDecodeArgs _args;
        internal KernelDecodeArgs(in Codec.KernelDecodeArgs args) => _args = args;
        public byte* Source => _args.Source;
        public byte* Destination => _args.Destination;
        public int Count => _args.Count;
        public int TypeIndex => _args.TypeIndex;
        public int RowOffset => _args.RowOffset;
        public FixedTypeRepairMode Repair => (FixedTypeRepairMode)_args.Repair;
        public void RecordRepair(int fieldIndex) => _args.Repairs.Push(TypeIndex, fieldIndex);
    }

    public readonly unsafe struct FixedValueKernelArgs
    {
        private readonly Codec.FixedValueKernelArgs _args;
        internal FixedValueKernelArgs(in Codec.FixedValueKernelArgs args) => _args = args;
        public byte* Values => _args.Values;
        public int Count => _args.Count;
        public int TypeIndex => _args.TypeIndex;
        public FixedTypeRepairMode Repair => (FixedTypeRepairMode)_args.Repair;
        public void RecordRepair(int fieldIndex) => _args.Repairs.Push(TypeIndex, fieldIndex);
    }

    public readonly struct ErrorWriter
    {
        private readonly Codec.ErrorWriter _writer;
        internal ErrorWriter(Codec.ErrorWriter writer) => _writer = writer;
        public void FixedValueInvalid(int typeIndex, int fieldIndex, long itemIndex) =>
            _writer.Push(StoredErrorCode.FixedValueInvalid, typeIndex, fieldIndex: fieldIndex, itemIndex: itemIndex);
    }

    internal struct KernelAdapter<TKernel> : Codec.ISectionKernel where TKernel : struct, ISectionKernel
    {
        public void Encode(in Codec.KernelEncodeArgs args, ref Codec.ErrorWriter errors)
        {
            var writer = new ErrorWriter(errors);
            default(TKernel).Encode(new KernelEncodeArgs(in args), ref writer);
        }

        public void Decode(in Codec.KernelDecodeArgs args, ref Codec.ErrorWriter errors)
        {
            var writer = new ErrorWriter(errors);
            default(TKernel).Decode(new KernelDecodeArgs(in args), ref writer);
        }
    }

    internal struct FixedValueKernelAdapter<TKernel> : Codec.IFixedValueKernel where TKernel : struct, IFixedValueKernel
    {
        public void ValidateAndNormalizeFixedValues(in Codec.FixedValueKernelArgs args, ref Codec.ErrorWriter errors)
        {
            var writer = new ErrorWriter(errors);
            default(TKernel).ValidateAndNormalizeFixedValues(new FixedValueKernelArgs(in args), ref writer);
        }
    }
}
