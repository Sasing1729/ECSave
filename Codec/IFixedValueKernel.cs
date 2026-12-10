namespace ECSave.Codec
{
    public unsafe interface IFixedValueKernel
    {
        void ValidateAndNormalizeFixedValues(in FixedValueKernelArgs args, ref ErrorWriter errors);
    }

    public unsafe struct FixedValueKernelArgs
    {
        public byte* Values;
        public int Count;
        public int TypeIndex;
        public FixedValueRepairPolicy Repair;
        public RepairWriter Repairs;
    }
}
