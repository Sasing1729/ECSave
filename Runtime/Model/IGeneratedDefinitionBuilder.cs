namespace ECSave.Model
{
    /// <summary>Generated-code-only view of the save definition builder.</summary>
    public interface IGeneratedDefinitionBuilder : global::ECSave.ISaveDefinitionBuilder
    {
        void AddGeneratedMigrationScheduler<T>(Registration.GeneratedCodec.LayoutHash from, Registration.GeneratedCodec.LayoutHash to,
            Registration.IStepMigrationScheduler scheduler) where T : unmanaged;
    }
}
