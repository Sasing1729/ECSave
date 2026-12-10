using ECSave;

namespace ECSave.Application.Diagnostics
{
    /// <summary>Maps DOD error codes to stable public failure and diagnostic categories.</summary>
    internal static class ErrorCodeMapper
    {
        public static void Map(StoredErrorCode code, bool applying, out FailureKind failure, out DiagnosticCode diagnostic)
        {
            diagnostic = DiagnosticCode.Other;
            switch (code)
            {
                case StoredErrorCode.BadMagic:
                case StoredErrorCode.BadChecksum:
                case StoredErrorCode.BoundsExceeded:
                case StoredErrorCode.LimitExceeded:
                case StoredErrorCode.SectionMalformed:
                case StoredErrorCode.ElementSizeMismatch:
                case StoredErrorCode.RefOffsetsMismatch:
                    failure = FailureKind.CorruptedData;
                    return;
                case StoredErrorCode.UnsupportedFormat:
                case StoredErrorCode.NewerGameData:
                    failure = FailureKind.VersionMismatch;
                    return;
                case StoredErrorCode.WorldIdentityMismatch:
                    failure = FailureKind.WorldIdentityMismatch;
                    return;
                case StoredErrorCode.SchemaNotFound:
                case StoredErrorCode.MigrationMissing:
                    failure = FailureKind.SchemaMigrationFailed;
                    diagnostic = DiagnosticCode.SchemaHashNotFound;
                    return;
                case StoredErrorCode.PiDuplicate:
                    failure = FailureKind.ValidationFailed;
                    diagnostic = DiagnosticCode.DuplicatePersistentId;
                    return;
                case StoredErrorCode.RefOutOfRange:
                    failure = FailureKind.ValidationFailed;
                    diagnostic = DiagnosticCode.InvalidReference;
                    return;
                case StoredErrorCode.MappingInvalid:
                    failure = FailureKind.ValidationFailed;
                    diagnostic = DiagnosticCode.InvalidMapping;
                    return;
                case StoredErrorCode.MissingNotification:
                    failure = FailureKind.DestroyNotificationMissing;
                    diagnostic = DiagnosticCode.MissingNotificationPersistentId;
                    return;
                case StoredErrorCode.SnapshotInconsistent:
                    failure = FailureKind.SnapshotConsistencyFailed;
                    return;
                case StoredErrorCode.CapacityExceeded:
                    failure = FailureKind.CapacityExceeded;
                    return;
                case StoredErrorCode.BaseStateMissing:
                    failure = FailureKind.BaseStateUnavailable;
                    return;
                case StoredErrorCode.BaseSourceMissing:
                    failure = FailureKind.BaseSourceUnresolved;
                    diagnostic = DiagnosticCode.BaseSourceUnresolved;
                    return;
                case StoredErrorCode.CompatibilityFailed:
                    failure = FailureKind.CompatibilityFailed;
                    return;
                case StoredErrorCode.FeatureMismatch:
                    failure = FailureKind.FeatureMismatch;
                    return;
                case StoredErrorCode.SyncFailed:
                    failure = FailureKind.SyncFailed;
                    return;
                case StoredErrorCode.ApplyError:
                    failure = FailureKind.ApplyFailed;
                    return;
                case StoredErrorCode.FixedValueInvalid:
                    failure = FailureKind.ValidationFailed;
                    return;
                default:
                    failure = applying ? FailureKind.ApplyFailed : FailureKind.ValidationFailed;
                    return;
            }
        }
    }
}
