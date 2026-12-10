namespace ECSave
{
    /// <summary>21.4 の全 25 値。値は凍結。</summary>
    public enum StoredErrorCode : ushort
    {
        BadMagic = 1,
        BadChecksum = 2,
        BoundsExceeded = 3,
        LimitExceeded = 4,
        SectionMalformed = 5,
        ElementSizeMismatch = 6,
        RefOffsetsMismatch = 7,
        UnsupportedFormat = 8,
        NewerGameData = 9,
        WorldIdentityMismatch = 10,
        SchemaNotFound = 11,
        MigrationMissing = 12,
        PiDuplicate = 13,
        RefOutOfRange = 14,
        MappingInvalid = 15,
        MissingNotification = 16,
        SnapshotInconsistent = 17,
        CapacityExceeded = 18,
        BaseStateMissing = 19,
        BaseSourceMissing = 20,
        CompatibilityFailed = 21,
        FeatureMismatch = 22,
        SyncFailed = 23,
        ApplyError = 24,
        FixedValueInvalid = 25,
    }
}
