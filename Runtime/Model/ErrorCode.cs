namespace ECSave
{
    public enum ErrorCode : ushort
    {
        BadMagic = (ushort)StoredErrorCode.BadMagic,
        BadChecksum = (ushort)StoredErrorCode.BadChecksum,
        BoundsExceeded = (ushort)StoredErrorCode.BoundsExceeded,
        LimitExceeded = (ushort)StoredErrorCode.LimitExceeded,
        SectionMalformed = (ushort)StoredErrorCode.SectionMalformed,
        ElementSizeMismatch = (ushort)StoredErrorCode.ElementSizeMismatch,
        RefOffsetsMismatch = (ushort)StoredErrorCode.RefOffsetsMismatch,
        UnsupportedFormat = (ushort)StoredErrorCode.UnsupportedFormat,
        NewerGameData = (ushort)StoredErrorCode.NewerGameData,
        WorldIdentityMismatch = (ushort)StoredErrorCode.WorldIdentityMismatch,
        SchemaNotFound = (ushort)StoredErrorCode.SchemaNotFound,
        MigrationMissing = (ushort)StoredErrorCode.MigrationMissing,
        PiDuplicate = (ushort)StoredErrorCode.PiDuplicate,
        RefOutOfRange = (ushort)StoredErrorCode.RefOutOfRange,
        MappingInvalid = (ushort)StoredErrorCode.MappingInvalid,
        MissingNotification = (ushort)StoredErrorCode.MissingNotification,
        SnapshotInconsistent = (ushort)StoredErrorCode.SnapshotInconsistent,
        CapacityExceeded = (ushort)StoredErrorCode.CapacityExceeded,
        BaseStateMissing = (ushort)StoredErrorCode.BaseStateMissing,
        BaseSourceMissing = (ushort)StoredErrorCode.BaseSourceMissing,
        CompatibilityFailed = (ushort)StoredErrorCode.CompatibilityFailed,
        FeatureMismatch = (ushort)StoredErrorCode.FeatureMismatch,
        SyncFailed = (ushort)StoredErrorCode.SyncFailed,
        ApplyError = (ushort)StoredErrorCode.ApplyError,
        FixedValueInvalid = (ushort)StoredErrorCode.FixedValueInvalid,
    }
}
