using System;
using System.Collections.Generic;
using ECSave;

namespace ECSave
{
    public enum ResultKind { Success, SuccessWithWarnings, Failure, Canceled, RollbackFailure }
    public enum WarningSeverity { RecommendedFix, Info }
    public enum WarningCode
    {
        ChunkComponentMerged, UnregisteredTypeDetected, CapacityThresholdReached, CapacityLimitReached,
        OutOfRegionMapping, UnresolvedEntityReference, OrderViolationInfo, PostLoadSyncIssue,
        FixedStringRepaired, OptionalSubSceneSkipped, UnregisteredTypeDetectionUnavailable
    }
    public enum FailureKind
    {
        CorruptedData, VersionMismatch, WorldIdentityMismatch, SchemaMigrationFailed, ValidationFailed,
        DestroyNotificationMissing, ConcurrentExecution, ApplyFailed, SnapshotConsistencyFailed,
        ContractViolation, SyncFailed, CapacityExceeded, BaseStateUnavailable, BaseSourceUnresolved,
        CompatibilityFailed, FeatureMismatch
    }
    public enum DiagnosticCode
    {
        MissingNotificationPersistentId, ChunkComponentRollbackLimit, SchemaHashNotFound,
        DuplicatePersistentId, InvalidMapping, InvalidReference, BaseSourceUnresolved, Other
    }
    public enum DiagnosticTargetKind { None, PersistentId, Type, Field, Section }

    public readonly struct WarningItem
    {
        public WarningCode Code { get; }
        public WarningSeverity Severity { get; }
        public string Message { get; }
        public string Target { get; }
        public string Remedy { get; }

        internal WarningItem(WarningCode code, WarningSeverity severity, string message, string target, string remedy)
        { Code = code; Severity = severity; Message = message; Target = target; Remedy = remedy; }
    }

    public readonly struct DiagnosticTarget
    {
        public DiagnosticTargetKind Kind { get; }
        public PersistentId PersistentId { get; }
        public string Name { get; }

        internal DiagnosticTarget(DiagnosticTargetKind kind, PersistentId persistentId, string name)
        { Kind = kind; PersistentId = persistentId; Name = name; }

        public static DiagnosticTarget ForPersistentId(PersistentId id) => new DiagnosticTarget(DiagnosticTargetKind.PersistentId, id, null);
        public static DiagnosticTarget ForType(string name) => new DiagnosticTarget(DiagnosticTargetKind.Type, default, name);
        public static DiagnosticTarget ForField(string path) => new DiagnosticTarget(DiagnosticTargetKind.Field, default, path);
        public static DiagnosticTarget ForSection(string name) => new DiagnosticTarget(DiagnosticTargetKind.Section, default, name);
    }

    public readonly struct DiagnosticItem
    {
        public DiagnosticCode Code { get; }
        public string Message { get; }
        public string Remedy { get; }
        public DiagnosticTarget Target { get; }

        internal DiagnosticItem(DiagnosticCode code, string message, string remedy, DiagnosticTarget target)
        { Code = code; Message = message; Remedy = remedy; Target = target; }
    }

    public readonly struct SaveDataInfo
    {
        public ushort FormatVersion { get; }
        public bool RequiresFullRestore => FormatVersion == SaveFormatConstants.FullRestoreFormatVersion;
        public ushort GameDataVersion { get; }
        public int EntityCount { get; }
        public int PersistentIdExistsCount { get; }
        public int PersistentIdNotExistsCount { get; }
        public long ByteSize { get; }
        public bool IsCompressed { get; }

        internal SaveDataInfo(ushort formatVersion, ushort gameDataVersion, int entityCount,
            int persistentIdExistsCount, int persistentIdNotExistsCount, long byteSize, bool isCompressed)
        {
            FormatVersion = formatVersion; GameDataVersion = gameDataVersion; EntityCount = entityCount;
            PersistentIdExistsCount = persistentIdExistsCount; PersistentIdNotExistsCount = persistentIdNotExistsCount;
            ByteSize = byteSize; IsCompressed = isCompressed;
        }
    }

    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
    public readonly struct SerializeResult
    {
        private static readonly IReadOnlyList<WarningItem> NoWarnings = Array.Empty<WarningItem>();
        private static readonly IReadOnlyList<DiagnosticItem> NoDiagnostics = Array.Empty<DiagnosticItem>();
        public ResultKind Kind { get; }
        public bool IsSuccess => Data != null && (Kind == ResultKind.Success || Kind == ResultKind.SuccessWithWarnings);
        public bool IsFailure => Kind == ResultKind.Failure || Kind == ResultKind.RollbackFailure;
        public bool IsCanceled => Kind == ResultKind.Canceled;
        public bool IsRollbackFailed => Kind == ResultKind.RollbackFailure;
        public FailureKind? FailureKind { get; }
        public IReadOnlyList<WarningItem> Warnings { get; }
        public IReadOnlyList<DiagnosticItem> Diagnostics { get; }
        public SaveDataInfo? Info { get; }
        public byte[] Data { get; }

        internal SerializeResult(ResultKind kind, FailureKind? failureKind = null,
            IReadOnlyList<WarningItem> warnings = null, IReadOnlyList<DiagnosticItem> diagnostics = null,
            SaveDataInfo? info = null, byte[] data = null)
        {
            Kind = kind; FailureKind = failureKind;
            Warnings = warnings ?? NoWarnings; Diagnostics = diagnostics ?? NoDiagnostics; Info = info; Data = data;
        }
    }

#nullable enable annotations
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
    public readonly struct LoadResult
    {
        private static readonly IReadOnlyList<WarningItem> NoWarnings = Array.Empty<WarningItem>();
        private static readonly IReadOnlyList<DiagnosticItem> NoDiagnostics = Array.Empty<DiagnosticItem>();
        public ResultKind Kind { get; }
        public bool IsSuccess => Kind == ResultKind.Success || Kind == ResultKind.SuccessWithWarnings;
        public bool IsFailure => Kind == ResultKind.Failure || Kind == ResultKind.RollbackFailure;
        public bool IsCanceled => Kind == ResultKind.Canceled;
        public bool IsRollbackFailed => Kind == ResultKind.RollbackFailure;
        public FailureKind? FailureKind { get; }
        public IReadOnlyList<WarningItem> Warnings { get; }
        public IReadOnlyList<DiagnosticItem> Diagnostics { get; }
        public PostLoadMappings? PostLoadMappings { get; }

        internal LoadResult(ResultKind kind, FailureKind? failureKind = null,
            IReadOnlyList<WarningItem>? warnings = null, IReadOnlyList<DiagnosticItem>? diagnostics = null,
            PostLoadMappings? postLoadMappings = null)
        {
            Kind = kind;
            FailureKind = failureKind;
            Warnings = warnings ?? NoWarnings;
            Diagnostics = diagnostics ?? NoDiagnostics;
            PostLoadMappings = kind == ResultKind.Success || kind == ResultKind.SuccessWithWarnings ? postLoadMappings : null;
        }
    }
#nullable restore annotations

    public readonly struct ExecutionOptions
    {
        public FixedTypeRepairMode FixedTypeRepair { get; }
        public bool DetectUnregisteredTypes { get; }
        public bool CollectPostLoadMappings { get; }

        public ExecutionOptions(FixedTypeRepairMode fixedTypeRepair = FixedTypeRepairMode.Repair,
            bool detectUnregisteredTypes = false, bool collectPostLoadMappings = false)
        {
            FixedTypeRepair = fixedTypeRepair;
            DetectUnregisteredTypes = detectUnregisteredTypes;
            CollectPostLoadMappings = collectPostLoadMappings;
        }
    }
}
