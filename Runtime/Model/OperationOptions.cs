namespace ECSave
{
    public readonly struct SaveOptions
    {
        public bool DetectUnregisteredTypes { get; }

        public SaveOptions(bool detectUnregisteredTypes) => DetectUnregisteredTypes = detectUnregisteredTypes;
    }

    public enum FixedTypeRepairMode
    {
        Repair = (int)FixedValueRepairPolicy.Repair,
        Fail = (int)FixedValueRepairPolicy.Fail
    }

    public readonly struct LoadOptions
    {
        public FixedTypeRepairMode FixedTypeRepair { get; }

        public LoadOptions(FixedTypeRepairMode fixedTypeRepair = FixedTypeRepairMode.Repair) =>
            FixedTypeRepair = fixedTypeRepair;
    }
}
