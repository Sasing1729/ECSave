using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using ECSave.Registration;

namespace ECSave.Model
{
    internal enum RegisteredTypeKind : byte
    {
        Component,
        Buffer,
        SharedComponent,
        ChunkComponent
    }

    internal enum SchemaDeclarationKind : byte
    {
        Rename,
        RenamedFrom,
        RenameType,
        Default,
        AllowWidening,
        MoveField,
        Flatten,
        Migration
    }

    internal sealed class SchemaDeclaration
    {
        public SchemaDeclarationKind Kind { get; }
        public string First { get; }
        public string Second { get; }
        public Type SourceType { get; }
        public Type DestinationType { get; }
        public Type StepType { get; }
        public object Value { get; }

        public SchemaDeclaration(SchemaDeclarationKind kind, string first = null, string second = null,
            Type sourceType = null, Type destinationType = null, Type stepType = null, object value = null)
        {
            Kind = kind;
            First = first;
            Second = second;
            SourceType = sourceType;
            DestinationType = destinationType;
            StepType = stepType;
            Value = value;
        }
    }

    internal sealed class TypeRegistrationDefinition
    {
        public Type Type { get; }
        public RegisteredTypeKind Kind { get; }
        public EntityMatch Match { get; }
        public bool DoNotTrack { get; }
        public bool OmitDestroyedEntities { get; }
        internal bool RestoreToExistingSingleton { get; }
        public IReadOnlyList<SchemaDeclaration> Schema { get; }

        public TypeRegistrationDefinition(Type type, RegisteredTypeKind kind, EntityMatch match,
            bool doNotTrack, bool omitDestroyedEntities, IReadOnlyList<SchemaDeclaration> schema,
            bool restoreToExistingSingleton = false)
        {
            Type = type;
            Kind = kind;
            Match = match;
            DoNotTrack = doNotTrack;
            OmitDestroyedEntities = omitDestroyedEntities;
            RestoreToExistingSingleton = restoreToExistingSingleton;
            var copy = new SchemaDeclaration[schema.Count];
            for (int i = 0; i < copy.Length; i++)
            {
                var item = schema[i];
                copy[i] = new SchemaDeclaration(item.Kind, item.First, item.Second, item.SourceType,
                    item.DestinationType, item.StepType, item.Value);
            }
            Schema = Array.AsReadOnly(copy);
        }
    }

    internal readonly struct EntityReferenceSelection : IEquatable<EntityReferenceSelection>
    {
        public Type ComponentType { get; }
        public string FieldPath { get; }

        public EntityReferenceSelection(Type componentType, string fieldPath)
        {
            ComponentType = componentType;
            FieldPath = fieldPath;
        }

        public bool Equals(EntityReferenceSelection other) => ComponentType == other.ComponentType && FieldPath == other.FieldPath;
        public override bool Equals(object obj) => obj is EntityReferenceSelection other && Equals(other);
        public override int GetHashCode() => unchecked(((ComponentType?.GetHashCode() ?? 0) * 397) ^ (FieldPath?.GetHashCode() ?? 0));
    }

    /// <summary>Immutable, World-independent result of evaluating one SaveScope registration.</summary>
    internal sealed class SaveDefinition
    {
        private readonly TypeRegistrationDefinition[] _registrations;
        private readonly Type[] _identityTypes;
        private readonly EntityReferenceSelection[] _entityReferences;
        private readonly EntityMatch[] _entitySelections;
        private readonly ReadOnlyCollection<TypeRegistrationDefinition> _readOnlyRegistrations;
        private readonly ReadOnlyCollection<Type> _readOnlyIdentityTypes;
        private readonly ReadOnlyCollection<EntityReferenceSelection> _readOnlyEntityReferences;
        private readonly ReadOnlyCollection<EntityMatch> _readOnlyEntitySelections;

        public ushort GameDataVersion { get; }
        public IReadOnlyList<TypeRegistrationDefinition> Registrations => _readOnlyRegistrations;
        public IReadOnlyList<Type> IdentityTypes => _readOnlyIdentityTypes;
        public IReadOnlyList<EntityReferenceSelection> EntityReferences => _readOnlyEntityReferences;
        public IReadOnlyList<EntityMatch> EntitySelections => _readOnlyEntitySelections;
        public IReadOnlyList<Type> IgnoredUnregisteredTypes { get; }
        public bool LogWarnings { get; }
        public bool LogFailures { get; }
        internal SaveRuntimeSettings RuntimeSettings { get; }
        internal IReadOnlyList<RegisteredStepMigration> StepMigrations { get; }

        public SaveDefinition(ushort gameDataVersion, IList<TypeRegistrationDefinition> registrations,
            IList<Type> identityTypes, IList<EntityReferenceSelection> entityReferences, IList<EntityMatch> entitySelections,
            ICollection<Type> ignoredUnregisteredTypes = null, bool logWarnings = true, bool logFailures = true)
            : this(gameDataVersion, registrations, identityTypes, entityReferences, entitySelections,
                ignoredUnregisteredTypes, logWarnings, logFailures, SaveRuntimeSettings.Default)
        {
        }

        internal SaveDefinition(ushort gameDataVersion, IList<TypeRegistrationDefinition> registrations,
            IList<Type> identityTypes, IList<EntityReferenceSelection> entityReferences, IList<EntityMatch> entitySelections,
            ICollection<Type> ignoredUnregisteredTypes, bool logWarnings, bool logFailures, SaveRuntimeSettings runtimeSettings,
            ICollection<RegisteredStepMigration> stepMigrations = null)
        {
            GameDataVersion = gameDataVersion;
            _registrations = Copy(registrations);
            _identityTypes = Copy(identityTypes);
            _entityReferences = Copy(entityReferences);
            _entitySelections = Copy(entitySelections);
            _readOnlyRegistrations = Array.AsReadOnly(_registrations);
            _readOnlyIdentityTypes = Array.AsReadOnly(_identityTypes);
            _readOnlyEntityReferences = Array.AsReadOnly(_entityReferences);
            _readOnlyEntitySelections = Array.AsReadOnly(_entitySelections);
            IgnoredUnregisteredTypes = Array.AsReadOnly(ignoredUnregisteredTypes == null
                ? Array.Empty<Type>() : Copy(ignoredUnregisteredTypes));
            LogWarnings = logWarnings;
            LogFailures = logFailures;
            RuntimeSettings = runtimeSettings;
            StepMigrations = Array.AsReadOnly(stepMigrations == null ? Array.Empty<RegisteredStepMigration>() : Copy(stepMigrations));
        }

        private static T[] Copy<T>(ICollection<T> source)
        {
            var result = new T[source.Count];
            source.CopyTo(result, 0);
            return result;
        }
    }

    internal enum SaveIdAllocation { Random, Seed, Sequence }

    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
    internal readonly struct SaveRuntimeSettings
    {
        internal static readonly SaveRuntimeSettings Default = new SaveRuntimeSettings(
            false, 100_000, 1_000_000, false, SaveIdAllocation.Random, 0, null);

        internal readonly bool CompressionEnabled, FailOnCapacityExceeded;
        internal readonly int CapacityWarnAt, CapacityLimit;
        internal readonly SaveIdAllocation IdAllocation;
        internal readonly ulong AllocationValue;
        internal readonly BaseSourceSettings BaseSource;

        internal SaveRuntimeSettings(bool compressionEnabled, int warnAt, int limit, bool failOnCapacityExceeded,
            SaveIdAllocation idAllocation, ulong allocationValue, BaseSourceSettings baseSource)
        {
            CompressionEnabled = compressionEnabled;
            CapacityWarnAt = warnAt;
            CapacityLimit = limit;
            FailOnCapacityExceeded = failOnCapacityExceeded;
            IdAllocation = idAllocation;
            AllocationValue = allocationValue;
            BaseSource = baseSource;
        }
    }

    internal sealed class BaseSourceSettings
    {
        internal readonly SubSceneValidation Validation;
        internal readonly bool ValidateRestoreMode;
        internal readonly IReadOnlyDictionary<Guid, RestoreMode> RestoreModes;

        internal BaseSourceSettings(SubSceneValidation validation, bool validateRestoreMode, IDictionary<Guid, RestoreMode> restoreModes)
        {
            Validation = validation;
            ValidateRestoreMode = validateRestoreMode;
            RestoreModes = new ReadOnlyDictionary<Guid, RestoreMode>(new Dictionary<Guid, RestoreMode>(restoreModes));
        }
    }
}
