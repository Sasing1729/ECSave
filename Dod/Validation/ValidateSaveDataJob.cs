using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;

namespace ECSave.Dod.Validation
{
    [BurstCompile]
    internal struct ValidateSaveDataJob : IJob
    {
        [ReadOnly] public NativeArray<byte> Bytes;
        [ReadOnly] public NativeArray<SectionEntry> Sections;
        public HeaderInfo Header;
        public ValidationBounds Bounds;
        public ValidationScratch Scratch;
        public NativeArray<StoredErrorCode> Error;

        public void Execute()
        {
            SaveDataValidator.Validate(Bytes, in Header, Sections, in Bounds, Scratch, out _, out var error);
            Error[0] = error;
        }

        internal bool TryGetCompletedView(out SaveDataView view, out StoredErrorCode error)
        {
            error = Error[0];
            view = error == default ? new SaveDataView(Bytes, in Header, Sections) : default;
            return error == default;
        }
    }
}
