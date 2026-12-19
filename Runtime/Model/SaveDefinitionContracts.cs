using System;
using System.ComponentModel;
using System.Linq.Expressions;

namespace ECSave
{
    /// <summary>Describes a conversion between two persisted component schema generations.</summary>
    public interface IMigrationStep<TOld, TNew>
        where TOld : unmanaged
        where TNew : unmanaged
    {
        void Migrate(in TOld source, ref TNew destination);
    }

    /// <summary>Common schema evolution declarations for a registered ECS type.</summary>
    public interface ISchemaRegistration<T> where T : unmanaged
    {
        ISchemaRegistration<T> Rename(string oldPath, string newPath);
        ISchemaRegistration<T> RenamedFrom(string oldTypeName);
        ISchemaRegistration<T> RenameType(string oldPath, string newTypeName);
        ISchemaRegistration<T> Default<TValue>(Expression<Func<T, TValue>> field, TValue value);
        ISchemaRegistration<T> AllowWidening<TOld, TNew>(Expression<Func<T, TNew>> field);
        /// <summary>Generated-code entry point. Application code should use <see cref="Default{TValue}"/>.</summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        ISchemaRegistration<T> DefaultPath<TValue>(string fieldPath, TValue value);
        /// <summary>Generated-code entry point. Application code should use <see cref="AllowWidening{TOld,TNew}"/>.</summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        ISchemaRegistration<T> AllowWideningPath<TOld, TNew>(string fieldPath);
        ISchemaRegistration<T> MoveField(string oldPath, string newPath);
        ISchemaRegistration<T> Flatten(string oldPath);
        ISchemaRegistration<T> AddMigration<TOld, TNew, TStep>()
            where TOld : unmanaged
            where TNew : unmanaged
            where TStep : struct, IMigrationStep<TOld, TNew>;
    }

    /// <summary>Registration chain for a component or dynamic buffer, which may carry an Entity query filter.</summary>
    public interface IFilteredTypeRegistration<T> : ISchemaRegistration<T> where T : unmanaged
    {
        IFilteredTypeRegistration<T> WithAll<T1>() where T1 : unmanaged;
        IFilteredTypeRegistration<T> WithAll<T1, T2>() where T1 : unmanaged where T2 : unmanaged;
        IFilteredTypeRegistration<T> WithAll<T1, T2, T3>() where T1 : unmanaged where T2 : unmanaged where T3 : unmanaged;
        IFilteredTypeRegistration<T> WithAll<T1, T2, T3, T4>() where T1 : unmanaged where T2 : unmanaged where T3 : unmanaged where T4 : unmanaged;
        IFilteredTypeRegistration<T> WithAny<T1>() where T1 : unmanaged;
        IFilteredTypeRegistration<T> WithAny<T1, T2>() where T1 : unmanaged where T2 : unmanaged;
        IFilteredTypeRegistration<T> WithAny<T1, T2, T3>() where T1 : unmanaged where T2 : unmanaged where T3 : unmanaged;
        IFilteredTypeRegistration<T> WithAny<T1, T2, T3, T4>() where T1 : unmanaged where T2 : unmanaged where T3 : unmanaged where T4 : unmanaged;
        IFilteredTypeRegistration<T> WithNone<T1>() where T1 : unmanaged;
        IFilteredTypeRegistration<T> WithNone<T1, T2>() where T1 : unmanaged where T2 : unmanaged;
        IFilteredTypeRegistration<T> WithNone<T1, T2, T3>() where T1 : unmanaged where T2 : unmanaged where T3 : unmanaged;
        IFilteredTypeRegistration<T> WithNone<T1, T2, T3, T4>() where T1 : unmanaged where T2 : unmanaged where T3 : unmanaged where T4 : unmanaged;
        IFilteredTypeRegistration<T> DoNotTrack();
        IFilteredTypeRegistration<T> OmitDestroyedEntities();
        IFilteredTypeRegistration<T> CollectDestroyedPersistentIds();
    }

    public interface IComponentRegistration<T> : IFilteredTypeRegistration<T> where T : unmanaged
    {
        IComponentRegistration<T> RestoreToExistingSingleton();
    }
    public interface IBufferRegistration<T> : IFilteredTypeRegistration<T> where T : unmanaged { }
    public interface ISharedComponentRegistration<T> : ISchemaRegistration<T> where T : unmanaged { }
    public interface IChunkComponentRegistration<T> : ISchemaRegistration<T> where T : unmanaged { }

    /// <summary>Builds a world-independent save definition from declarative registrations.</summary>
    public interface ISaveDefinitionBuilder
    {
        IComponentRegistration<T> RegisterComponent<T>() where T : unmanaged;
        IBufferRegistration<T> RegisterBuffer<T>() where T : unmanaged;
        ISharedComponentRegistration<T> RegisterSharedComponent<T>() where T : unmanaged;
        IChunkComponentRegistration<T> RegisterChunkComponent<T>() where T : unmanaged;
        ISaveDefinitionBuilder SelectEntityReference<T>(Expression<Func<T, Unity.Entities.Entity>> field) where T : unmanaged;
        /// <summary>Generated-code entry point. Application code should use the expression-based overload.</summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        ISaveDefinitionBuilder SelectEntityReferencePath<T>(string fieldPath) where T : unmanaged;
        ISaveDefinitionBuilder SelectEntities(Func<EntityMatch, EntityMatch> build);
        ISaveDefinitionBuilder DeclareIdentity<T>() where T : unmanaged;
        ISaveDefinitionBuilder GameDataVersion(ushort version);
        ISaveDefinitionBuilder ConfigureAdvanced(Action<IAdvancedSaveDefinitionBuilder> configure);
        ISaveDefinitionBuilder ConfigureLogging(Action<ILoggingOptionsBuilder> configure);
    }

    public interface IAdvancedSaveDefinitionBuilder
    {
        void IgnoreUnregisteredType<T>() where T : unmanaged;
        void Compression();
        void Capacity(Action<ICapacityOptionsBuilder> configure);
        void DeterministicPersistentIds(Action<IDeterministicPersistentIdBuilder> configure);
        void UseBaseSource(Action<IBaseSourceOptionsBuilder> configure);
        void Tracking(Action<ITrackingOptionsBuilder> configure);
    }

    public interface ICapacityOptionsBuilder
    {
        ICapacityOptionsBuilder WarnAt(int count);
        ICapacityOptionsBuilder Limit(int count);
        ICapacityOptionsBuilder FailOnExceed(bool enabled);
    }

    public interface IDeterministicPersistentIdBuilder
    {
        void Seed(ulong value);
        void Sequence(ulong start);
    }

    public interface ITrackingOptionsBuilder
    {
        void Exclude<T>() where T : unmanaged;
        void CollectDestroyedPersistentIds<T>() where T : unmanaged;
    }

    public enum SubSceneValidation { None, SceneGuid, Strict }
    public enum RestoreMode { Required, Optional }

    public interface IBaseSourceOptionsBuilder
    {
        IBaseSourceOptionsBuilder SubSceneValidation(SubSceneValidation validation);
        IBaseSourceOptionsBuilder ValidateRestoreMode(bool enabled);
        IBaseSourceOptionsBuilder RestoreMode(string sceneGuid, RestoreMode mode);
    }

    public interface ILoggingOptionsBuilder
    {
        ILoggingOptionsBuilder EnableWarnings(bool enabled);
        ILoggingOptionsBuilder EnableFailures(bool enabled);
    }
}
