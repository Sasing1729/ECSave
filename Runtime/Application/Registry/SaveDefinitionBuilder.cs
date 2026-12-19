using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using ECSave.Model;
using ECSave.Registration;

namespace ECSave.Application.Registry
{
    /// <summary>Collects declarative registrations and freezes them into a World-independent definition.</summary>
    internal sealed class SaveDefinitionBuilder : ISaveDefinitionBuilder, IGeneratedDefinitionBuilder
    {
        private readonly IMemberNameReader _memberNameReader;
        private readonly Dictionary<Type, MutableTypeRegistration> _registrations = new Dictionary<Type, MutableTypeRegistration>();
        private readonly List<MutableTypeRegistration> _registrationOrder = new List<MutableTypeRegistration>();
        private readonly List<Type> _identityTypes = new List<Type>();
        private readonly List<EntityReferenceSelection> _entityReferences = new List<EntityReferenceSelection>();
        private readonly List<EntityMatch> _entitySelections = new List<EntityMatch>();
        private readonly List<RegisteredStepMigration> _stepMigrations = new List<RegisteredStepMigration>();
        private readonly AdvancedSaveSettingsBuilder _advanced = new AdvancedSaveSettingsBuilder();
        private readonly LoggingSettings _logging = new LoggingSettings();
        private ushort _gameDataVersion;

        public SaveDefinitionBuilder(IMemberNameReader memberNameReader = null)
        {
            _memberNameReader = memberNameReader;
        }

        public IComponentRegistration<T> RegisterComponent<T>() where T : unmanaged
        {
            return new RegistrationHandle<T>(AddRegistration(typeof(T), RegisteredTypeKind.Component), _memberNameReader);
        }

        public IBufferRegistration<T> RegisterBuffer<T>() where T : unmanaged
        {
            return new RegistrationHandle<T>(AddRegistration(typeof(T), RegisteredTypeKind.Buffer), _memberNameReader);
        }

        public ISharedComponentRegistration<T> RegisterSharedComponent<T>() where T : unmanaged
        {
            return new RegistrationHandle<T>(AddRegistration(typeof(T), RegisteredTypeKind.SharedComponent), _memberNameReader);
        }

        public IChunkComponentRegistration<T> RegisterChunkComponent<T>() where T : unmanaged
        {
            return new RegistrationHandle<T>(AddRegistration(typeof(T), RegisteredTypeKind.ChunkComponent), _memberNameReader);
        }

        public ISaveDefinitionBuilder SelectEntityReference<T>(Expression<Func<T, Unity.Entities.Entity>> field) where T : unmanaged
        {
            RegistrationArguments.ThrowIfNullCompat(field, nameof(field));
            if (_memberNameReader == null)
                throw new InvalidOperationException("Expression-based registration is available only in the Editor cold path.");
            return SelectEntityReferencePath<T>(_memberNameReader.ReadMemberPath(field));
        }

        public ISaveDefinitionBuilder SelectEntityReferencePath<T>(string fieldPath) where T : unmanaged
        {
            RegistrationArguments.ValidatePath(fieldPath, nameof(fieldPath));
            var selection = new EntityReferenceSelection(typeof(T), fieldPath);
            if (_entityReferences.Contains(selection))
                throw new InvalidOperationException($"Entity reference field '{fieldPath}' is already selected for '{typeof(T).FullName}'.");
            _entityReferences.Add(selection);
            return this;
        }

        public ISaveDefinitionBuilder SelectEntities(Func<EntityMatch, EntityMatch> build)
        {
            RegistrationArguments.ThrowIfNullCompat(build, nameof(build));
            _entitySelections.Add(build(EntityMatch.Empty));
            return this;
        }

        public ISaveDefinitionBuilder DeclareIdentity<T>() where T : unmanaged
        {
            var type = typeof(T);
            if (_identityTypes.Contains(type))
                throw new InvalidOperationException($"Identity type '{type.FullName}' is already declared.");
            _identityTypes.Add(type);
            return this;
        }

        public ISaveDefinitionBuilder GameDataVersion(ushort version)
        {
            _gameDataVersion = version;
            return this;
        }

        public ISaveDefinitionBuilder ConfigureAdvanced(Action<IAdvancedSaveDefinitionBuilder> configure)
        {
            RegistrationArguments.ThrowIfNullCompat(configure, nameof(configure));
            configure(_advanced);
            return this;
        }

        public ISaveDefinitionBuilder ConfigureLogging(Action<ILoggingOptionsBuilder> configure)
        {
            RegistrationArguments.ThrowIfNullCompat(configure, nameof(configure));
            configure(_logging);
            return this;
        }

        internal SaveDefinition Build()
        {
            if (_advanced.CollectedTypes.Count != 0)
                throw new InvalidOperationException("Remove CollectDestroyedPersistentIds. Serialization retains deletion records for each independent output.");
            ValidateEntityReferenceKinds();
            var settings = _advanced.Build();
            var registrations = new List<TypeRegistrationDefinition>(_registrationOrder.Count);
            foreach (var registration in _registrationOrder)
            {
                registration.DoNotTrack |= _advanced.ExcludedTrackingTypes.Contains(registration.Type);

                if (registration.CollectDestroyedPersistentIds)
                    throw new InvalidOperationException($"Remove CollectDestroyedPersistentIds for {registration.Type}. Serialization retains deletion records for each independent output.");
                if (registration.OmitDestroyed && (registration.DoNotTrack || registration.RestoreToExistingSingleton ||
                    !registration.Match.IsEmpty || settings.IdAllocation != SaveIdAllocation.Random ||
                    registration.Kind is not (RegisteredTypeKind.Component or RegisteredTypeKind.Buffer)))
                    throw new InvalidOperationException($"OmitDestroyedEntities for {registration.Type} requires an unfiltered, automatically tracked component or buffer with random IDs and no singleton binding.");
                registrations.Add(registration.Build());
            }
            return new SaveDefinition(_gameDataVersion, registrations, _identityTypes, _entityReferences, _entitySelections,
                _advanced.IgnoredUnregisteredTypes, _logging.Warnings, _logging.Failures, settings, _stepMigrations);
        }

        public void AddGeneratedMigrationScheduler<T>(ECSave.Registration.GeneratedCodec.LayoutHash from, ECSave.Registration.GeneratedCodec.LayoutHash to,
            IStepMigrationScheduler scheduler) where T : unmanaged => AddMigrationScheduler<T>(from.Value, to.Value, scheduler);

        internal void AddMigrationScheduler<T>(Bytes16 fromSchema, Bytes16 toSchema, IStepMigrationScheduler scheduler)
            where T : unmanaged
        {
            RegistrationArguments.ThrowIfNullCompat(scheduler, nameof(scheduler));
            _stepMigrations.Add(new RegisteredStepMigration(typeof(T), fromSchema, toSchema, scheduler));
        }

        private sealed class LoggingSettings : ILoggingOptionsBuilder
        {
            internal bool Warnings { get; private set; } = true;
            internal bool Failures { get; private set; } = true;

            public ILoggingOptionsBuilder EnableWarnings(bool enabled)
            {
                Warnings = enabled;
                return this;
            }

            public ILoggingOptionsBuilder EnableFailures(bool enabled)
            {
                Failures = enabled;
                return this;
            }
        }

        private void ValidateEntityReferenceKinds()
        {
            foreach (var reference in _entityReferences)
            {
                if (!_registrations.TryGetValue(reference.ComponentType, out var registration)) continue;
                if (registration.Kind != RegisteredTypeKind.SharedComponent && registration.Kind != RegisteredTypeKind.ChunkComponent) continue;
                throw new InvalidOperationException(
                    $"Entity reference '{reference.FieldPath}' on '{reference.ComponentType.FullName}' cannot be selected because SharedComponent and Chunk Component Entity fields are always restored as Entity.Null. Use a Component or Buffer field.");
            }
        }

        private MutableTypeRegistration AddRegistration(Type type, RegisteredTypeKind kind)
        {
            if (_registrations.ContainsKey(type))
                throw new InvalidOperationException($"Type '{type.FullName}' is registered more than once.");
            var registration = new MutableTypeRegistration(type, kind);
            _registrations.Add(type, registration);
            _registrationOrder.Add(registration);
            return registration;
        }

        private sealed class MutableTypeRegistration
        {
            public readonly Type Type;
            public readonly RegisteredTypeKind Kind;
            public EntityMatch Match;
            public bool DoNotTrack;
            public bool CollectDestroyedPersistentIds;
            public bool OmitDestroyed;
            public bool RestoreToExistingSingleton;
            public readonly List<SchemaDeclaration> Schema = new List<SchemaDeclaration>();

            public MutableTypeRegistration(Type type, RegisteredTypeKind kind) { Type = type; Kind = kind; }

            public TypeRegistrationDefinition Build() => new TypeRegistrationDefinition(Type, Kind, Match,
                DoNotTrack, OmitDestroyed, Schema, RestoreToExistingSingleton);
        }

        private sealed class RegistrationHandle<T> : IComponentRegistration<T>, IBufferRegistration<T>,
            ISharedComponentRegistration<T>, IChunkComponentRegistration<T> where T : unmanaged
        {
            private readonly MutableTypeRegistration _registration;
            private readonly IMemberNameReader _memberNameReader;

            public RegistrationHandle(MutableTypeRegistration registration, IMemberNameReader memberNameReader)
            { _registration = registration; _memberNameReader = memberNameReader; }

            public IComponentRegistration<T> RestoreToExistingSingleton()
            {
                if (_registration.Kind != RegisteredTypeKind.Component)
                    throw new InvalidOperationException("Existing singleton restoration requires a Component registration.");
                _registration.RestoreToExistingSingleton = true;
                return this;
            }

            public ISchemaRegistration<T> Rename(string oldPath, string newPath)
            {
                RegistrationArguments.ValidatePath(oldPath, nameof(oldPath)); RegistrationArguments.ValidatePath(newPath, nameof(newPath));
                Add(SchemaDeclarationKind.Rename, oldPath, newPath); return this;
            }

            public ISchemaRegistration<T> RenamedFrom(string oldTypeName)
            {
                RegistrationArguments.ValidatePath(oldTypeName, nameof(oldTypeName)); Add(SchemaDeclarationKind.RenamedFrom, oldTypeName); return this;
            }

            public ISchemaRegistration<T> RenameType(string oldPath, string newTypeName)
            {
                RegistrationArguments.ValidatePath(oldPath, nameof(oldPath)); RegistrationArguments.ValidatePath(newTypeName, nameof(newTypeName));
                Add(SchemaDeclarationKind.RenameType, oldPath, newTypeName); return this;
            }

            public ISchemaRegistration<T> Default<TValue>(Expression<Func<T, TValue>> field, TValue value)
            {
                RegistrationArguments.ThrowIfNullCompat(field, nameof(field));
                Add(SchemaDeclarationKind.Default, ReadPath(field), value: value);
                return this;
            }

            public ISchemaRegistration<T> AllowWidening<TOld, TNew>(Expression<Func<T, TNew>> field)
            {
                RegistrationArguments.ThrowIfNullCompat(field, nameof(field));
                Add(SchemaDeclarationKind.AllowWidening, ReadPath(field), sourceType: typeof(TOld), destinationType: typeof(TNew));
                return this;
            }

            public ISchemaRegistration<T> DefaultPath<TValue>(string fieldPath, TValue value)
            {
                RegistrationArguments.ValidatePath(fieldPath, nameof(fieldPath));
                Add(SchemaDeclarationKind.Default, fieldPath, value: value); return this;
            }

            public ISchemaRegistration<T> AllowWideningPath<TOld, TNew>(string fieldPath)
            {
                RegistrationArguments.ValidatePath(fieldPath, nameof(fieldPath));
                Add(SchemaDeclarationKind.AllowWidening, fieldPath, sourceType: typeof(TOld), destinationType: typeof(TNew));
                return this;
            }

            public ISchemaRegistration<T> MoveField(string oldPath, string newPath)
            {
                RegistrationArguments.ValidatePath(oldPath, nameof(oldPath)); RegistrationArguments.ValidatePath(newPath, nameof(newPath));
                Add(SchemaDeclarationKind.MoveField, oldPath, newPath); return this;
            }

            public ISchemaRegistration<T> Flatten(string oldPath)
            {
                RegistrationArguments.ValidatePath(oldPath, nameof(oldPath)); Add(SchemaDeclarationKind.Flatten, oldPath); return this;
            }

            public ISchemaRegistration<T> AddMigration<TOld, TNew, TStep>()
                where TOld : unmanaged where TNew : unmanaged where TStep : struct, IMigrationStep<TOld, TNew>
            {
                Add(SchemaDeclarationKind.Migration, sourceType: typeof(TOld), destinationType: typeof(TNew), stepType: typeof(TStep));
                return this;
            }

            public IFilteredTypeRegistration<T> WithAll<T1>() where T1 : unmanaged { _registration.Match = _registration.Match.WithAll<T1>(); return this; }
            public IFilteredTypeRegistration<T> WithAll<T1, T2>() where T1 : unmanaged where T2 : unmanaged { _registration.Match = _registration.Match.WithAll<T1, T2>(); return this; }
            public IFilteredTypeRegistration<T> WithAll<T1, T2, T3>() where T1 : unmanaged where T2 : unmanaged where T3 : unmanaged { _registration.Match = _registration.Match.WithAll<T1, T2, T3>(); return this; }
            public IFilteredTypeRegistration<T> WithAll<T1, T2, T3, T4>() where T1 : unmanaged where T2 : unmanaged where T3 : unmanaged where T4 : unmanaged { _registration.Match = _registration.Match.WithAll<T1, T2, T3, T4>(); return this; }
            public IFilteredTypeRegistration<T> WithAny<T1>() where T1 : unmanaged { _registration.Match = _registration.Match.WithAny<T1>(); return this; }
            public IFilteredTypeRegistration<T> WithAny<T1, T2>() where T1 : unmanaged where T2 : unmanaged { _registration.Match = _registration.Match.WithAny<T1, T2>(); return this; }
            public IFilteredTypeRegistration<T> WithAny<T1, T2, T3>() where T1 : unmanaged where T2 : unmanaged where T3 : unmanaged { _registration.Match = _registration.Match.WithAny<T1, T2, T3>(); return this; }
            public IFilteredTypeRegistration<T> WithAny<T1, T2, T3, T4>() where T1 : unmanaged where T2 : unmanaged where T3 : unmanaged where T4 : unmanaged { _registration.Match = _registration.Match.WithAny<T1, T2, T3, T4>(); return this; }
            public IFilteredTypeRegistration<T> WithNone<T1>() where T1 : unmanaged { _registration.Match = _registration.Match.WithNone<T1>(); return this; }
            public IFilteredTypeRegistration<T> WithNone<T1, T2>() where T1 : unmanaged where T2 : unmanaged { _registration.Match = _registration.Match.WithNone<T1, T2>(); return this; }
            public IFilteredTypeRegistration<T> WithNone<T1, T2, T3>() where T1 : unmanaged where T2 : unmanaged where T3 : unmanaged { _registration.Match = _registration.Match.WithNone<T1, T2, T3>(); return this; }
            public IFilteredTypeRegistration<T> WithNone<T1, T2, T3, T4>() where T1 : unmanaged where T2 : unmanaged where T3 : unmanaged where T4 : unmanaged { _registration.Match = _registration.Match.WithNone<T1, T2, T3, T4>(); return this; }
            public IFilteredTypeRegistration<T> DoNotTrack() { _registration.DoNotTrack = true; return this; }
            public IFilteredTypeRegistration<T> OmitDestroyedEntities() { _registration.OmitDestroyed = true; return this; }
            public IFilteredTypeRegistration<T> CollectDestroyedPersistentIds() { _registration.CollectDestroyedPersistentIds = true; return this; }

            private string ReadPath(LambdaExpression expression)
            {
                if (_memberNameReader == null)
                    throw new InvalidOperationException("Expression-based registration is available only in the Editor cold path.");
                var path = _memberNameReader.ReadMemberPath(expression);
                RegistrationArguments.ValidatePath(path, nameof(expression));
                return path;
            }

            private void Add(SchemaDeclarationKind kind, string first = null, string second = null,
                Type sourceType = null, Type destinationType = null, Type stepType = null, object value = null) =>
                _registration.Schema.Add(new SchemaDeclaration(kind, first, second, sourceType, destinationType, stepType, value));
        }
    }

    internal sealed class AdvancedSaveSettingsBuilder : IAdvancedSaveDefinitionBuilder, ICapacityOptionsBuilder,
        IDeterministicPersistentIdBuilder, ITrackingOptionsBuilder, IBaseSourceOptionsBuilder
    {
        internal readonly HashSet<Type> IgnoredUnregisteredTypes = new HashSet<Type>();
        internal readonly HashSet<Type> ExcludedTrackingTypes = new HashSet<Type>();
        internal readonly HashSet<Type> CollectedTypes = new HashSet<Type>();
        private readonly Dictionary<Guid, RestoreMode> _restoreModes = new Dictionary<Guid, RestoreMode>();
        private int _warnAt = SaveRuntimeSettings.Default.CapacityWarnAt;
        private int _limit = SaveRuntimeSettings.Default.CapacityLimit;
        private bool _compression, _failOnExceed, _baseSource, _validateRestoreMode;
        private SubSceneValidation _validation = ECSave.SubSceneValidation.Strict;
        private SaveIdAllocation _allocation;
        private ulong _allocationValue;

        public void IgnoreUnregisteredType<T>() where T : unmanaged => IgnoredUnregisteredTypes.Add(typeof(T));
        public void Compression() => _compression = true;

        public void Capacity(Action<ICapacityOptionsBuilder> configure)
        {
            RegistrationArguments.ThrowIfNullCompat(configure, nameof(configure));
            configure(this);
        }

        public void Tracking(Action<ITrackingOptionsBuilder> configure)
        {
            RegistrationArguments.ThrowIfNullCompat(configure, nameof(configure));
            configure(this);
        }

        public void DeterministicPersistentIds(Action<IDeterministicPersistentIdBuilder> configure)
        {
            RegistrationArguments.ThrowIfNullCompat(configure, nameof(configure));
            if (_allocation != SaveIdAllocation.Random) throw new InvalidOperationException("PI allocation is already configured.");
            configure(this);
            if (_allocation == SaveIdAllocation.Random)
                throw new InvalidOperationException("Choose Seed or Sequence for deterministic PI allocation.");
        }

        public void UseBaseSource(Action<IBaseSourceOptionsBuilder> configure)
        {
            RegistrationArguments.ThrowIfNullCompat(configure, nameof(configure));
            configure(this);
            _baseSource = true;
        }

        public ICapacityOptionsBuilder WarnAt(int count) { _warnAt = count; return this; }
        public ICapacityOptionsBuilder Limit(int count) { _limit = count; return this; }
        public ICapacityOptionsBuilder FailOnExceed(bool enabled) { _failOnExceed = enabled; return this; }
        public void Exclude<T>() where T : unmanaged => ExcludedTrackingTypes.Add(typeof(T));
        public void CollectDestroyedPersistentIds<T>() where T : unmanaged => CollectedTypes.Add(typeof(T));
        public void Seed(ulong value) => SelectAllocation(SaveIdAllocation.Seed, value);
        public void Sequence(ulong start) => SelectAllocation(SaveIdAllocation.Sequence, start);

        public IBaseSourceOptionsBuilder SubSceneValidation(SubSceneValidation validation)
        {
            if (validation is not (ECSave.SubSceneValidation.None or ECSave.SubSceneValidation.SceneGuid or ECSave.SubSceneValidation.Strict))
                throw new ArgumentOutOfRangeException(nameof(validation));
            _validation = validation;
            return this;
        }

        public IBaseSourceOptionsBuilder ValidateRestoreMode(bool enabled) { _validateRestoreMode = enabled; return this; }

        public IBaseSourceOptionsBuilder RestoreMode(string sceneGuid, RestoreMode mode)
        {
            if (!Guid.TryParseExact(sceneGuid, "N", out var id)) throw new ArgumentException("Expected a 32-digit scene GUID.", nameof(sceneGuid));
            if (mode is not (ECSave.RestoreMode.Required or ECSave.RestoreMode.Optional))
                throw new ArgumentOutOfRangeException(nameof(mode));
            _restoreModes[id] = mode;
            return this;
        }

        internal SaveRuntimeSettings Build()
        {
            if (_warnAt <= 0 || _limit < _warnAt)
                throw new InvalidOperationException("PI capacity requires 0 < WarnAt <= Limit.");
            var baseSource = _baseSource ? new BaseSourceSettings(_validation, _validateRestoreMode, _restoreModes) : null;
            return new SaveRuntimeSettings(_compression, _warnAt, _limit, _failOnExceed, _allocation, _allocationValue, baseSource);
        }

        private void SelectAllocation(SaveIdAllocation mode, ulong value)
        {
            if (_allocation != SaveIdAllocation.Random) throw new InvalidOperationException("PI allocation is already configured.");
            _allocation = mode;
            _allocationValue = value;
        }
    }


    internal static class RegistrationArguments
    {
        internal static void ValidatePath(string path, string parameterName)
        {
            if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("A field path is required.", parameterName);
        }

        internal static void ThrowIfNullCompat(object value, string parameterName)
        {
#if NET6_0_OR_GREATER
            ArgumentNullException.ThrowIfNull(value, parameterName);
#else
#pragma warning disable CA1510 // Unity's API compatibility level does not provide ArgumentNullException.ThrowIfNull.
            if (value == null) throw new ArgumentNullException(parameterName);
#pragma warning restore CA1510
#endif
        }
    }
}
