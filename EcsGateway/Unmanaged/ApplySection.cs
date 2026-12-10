namespace ECSave.EcsGateway.Unmanaged
{
    /// <summary>Capability issued after the apply boundary has completed tracked jobs.</summary>
    internal readonly struct ApplySection
    {
        private readonly byte _issued;

        internal bool IsValid => _issued == 1;

        private ApplySection(byte issued) => _issued = issued;

        // Reserved for EcsStructural.BeginApplySection.
        internal static ApplySection Issue() => new ApplySection(1);
    }
}
