using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using ECSave.Application.Execution;
using ECSave.Codec.Store;
using ECSave.Dod.Store;
using ECSave.EcsGateway.Managed;
using ECSave.Model;
using ECSave.Registration;
using Unity.Collections;

namespace ECSave.Application.Registry
{
    internal sealed class CompiledRegistry : IDisposable
    {
        private readonly BufferScope _buffers;
        private readonly CompiledRegistryView _view;
        internal IReadOnlyList<IKernelScheduler> Schedulers { get; }
        internal IReadOnlyDictionary<(ulong TypeKey, Bytes16 From, Bytes16 To), IStepMigrationScheduler> MigrationSchedulers { get; }

        internal CompiledRegistry(BufferScope buffers, in CompiledRegistryView view, IKernelScheduler[] schedulers,
            IReadOnlyDictionary<(ulong TypeKey, Bytes16 From, Bytes16 To), IStepMigrationScheduler> migrationSchedulers)
        {
            _buffers = buffers;
            _view = view;
            Schedulers = Array.AsReadOnly(schedulers);
            MigrationSchedulers = migrationSchedulers;
        }

        internal CompiledRegistryView View => !_buffers.IsDisposed ? _view : throw new ObjectDisposedException(nameof(CompiledRegistry));

        public void Dispose() => _buffers.Dispose();
    }

    internal static class CompiledRegistryBuilder
    {
        internal static CompiledRegistry Build(SaveDefinition definition, LockSchemaLayouts lockData = null,
            Func<Type, IKernelScheduler> resolveScheduler = null)
        {
            if (definition == null) throw new ArgumentNullException(nameof(definition));
            lockData ??= LockSchemaLayouts.Generated;
            resolveScheduler ??= KernelRegistry.Find;
            var registrations = ResolveRegistrations(definition, lockData, resolveScheduler);
            var migrationSchedulers = new Dictionary<(ulong, Bytes16, Bytes16), IStepMigrationScheduler>();
            if (definition.StepMigrations.Count != 0)
            {
                var keys = new Dictionary<Type, ulong>();
                foreach (var (registration, _, current) in registrations) keys.Add(registration.Type, current.TypeKey);
                var stepPlans = new HashSet<(ulong, Bytes16, Bytes16)>();
                foreach (var plan in lockData.MigrationPlans)
                    if (plan.RequiresStep) stepPlans.Add((plan.TypeKey, plan.From, plan.To));
                foreach (var step in definition.StepMigrations)
                {
                    if (!keys.TryGetValue(step.LogicalType, out ulong key) ||
                        !migrationSchedulers.TryAdd((key, step.From, step.To), step.Scheduler))
                        throw new InvalidOperationException($"Invalid or duplicate migration scheduler for '{step.LogicalType.FullName}'.");
                    if (!stepPlans.Contains((key, step.From, step.To)))
                        throw new InvalidOperationException(
                            $"No generated Step plan matches AddMigration for '{step.LogicalType.FullName}' " +
                            $"({FormatHash(step.From)} -> {FormatHash(step.To)}). Run schema update and rebuild.");
                }
            }
            var fields = new List<FieldDescriptor>();
            var references = new List<EntityRefDescriptor>();
            var selected = new HashSet<EntityReferenceSelection>(definition.EntityReferences);
            var filters = new List<FilterDescriptor>();
            var filterTypeIndices = new List<int>();
            var types = new TypeDescriptor[registrations.Length];
            var schedulers = new IKernelScheduler[registrations.Length];
            for (int i = 0; i < registrations.Length; i++)
            {
                var (registration, scheduler, current) = registrations[i];
                var layout = scheduler.Layout;
                var descriptor = new TypeDescriptor
                {
                    TypeKey = current.TypeKey, SchemaHash = current.SchemaHash, Kind = current.Kind,
                    RuntimeSize = layout.RuntimeSize, ElementSize = layout.ElementSize,
                    TypeIndex = EcsTypes.GetRuntimeTypeIndex(registration.Type), KernelIndex = i,
                    FieldStart = fields.Count, FieldCount = layout.Fields.Length, RefStart = references.Count,
                    Flags = layout.Flags & (TypeFlags.Enableable | TypeFlags.HasEntityRef | TypeFlags.ZeroSize | TypeFlags.BlockCopy),
                    FilterIndex = -1, RestoreToExistingSingleton = registration.RestoreToExistingSingleton,
                };
                EcsTypes.GetLoadComponentType(current.Kind, descriptor.TypeIndex);
                if (registration.DoNotTrack || registration.RestoreToExistingSingleton)
                    descriptor.Flags |= TypeFlags.TrackExcluded;
                if (registration.CollectDestroyedPersistentIds) descriptor.Flags |= TypeFlags.CollectOnDestroy;
                foreach (var field in layout.Fields)
                {
                    fields.Add(new FieldDescriptor { RuntimeOffset = field.RuntimeOffset, CanonicalOffset = field.CanonicalOffset,
                        Size = field.Size, Code = (byte)field.Code, Flags = field.Flags });
                    if (field.Code != FieldCode.EntityRef || (current.Kind != TypeKind.Component && current.Kind != TypeKind.Buffer)) continue;
                    references.Add(new EntityRefDescriptor { RuntimeOffset = field.RuntimeOffset, CanonicalOffset = field.CanonicalOffset,
                        Declared = selected.Remove(new EntityReferenceSelection(registration.Type, field.Path)) });
                }
                descriptor.RefCount = references.Count - descriptor.RefStart;
                var match = registration.Match;
                if (registration.RestoreToExistingSingleton)
                    descriptor.SingletonConditionSignature = SingletonRestoreSignature.ForCondition(in match);
                if (match.AllTypes.Length != 0 || match.AnyTypes.Length != 0 || match.NoneTypes.Length != 0)
                {
                    if (current.Kind != TypeKind.Component && current.Kind != TypeKind.Buffer)
                        throw new InvalidOperationException($"'{registration.Type.FullName}' does not support registration filters.");
                    descriptor.Flags |= TypeFlags.HasFilter;
                    descriptor.FilterIndex = filters.Count;
                    filters.Add(CompileFilter(match, filterTypeIndices));
                }
                types[i] = descriptor;
                schedulers[i] = scheduler;
            }
            foreach (var selection in selected)
                throw new InvalidOperationException($"'{selection.ComponentType.FullName}.{selection.FieldPath}' is not a registered Component or Buffer Entity field.");

            var buffers = new BufferScope();
            try
            {
                var view = new CompiledRegistryView(Copy(buffers, types), Copy(buffers, fields.ToArray()), Copy(buffers, references.ToArray()),
                    Copy(buffers, filters.ToArray()), Copy(buffers, filterTypeIndices.ToArray()),
                    LockMigrationPlan.Compile(lockData.MigrationPlans, types, buffers));
                return new CompiledRegistry(buffers, in view, schedulers, migrationSchedulers);
            }
            catch
            {
                buffers.Dispose();
                throw;
            }
        }

        private static (TypeRegistrationDefinition Registration, IKernelScheduler Scheduler, CurrentSchemaLayout Current)[] ResolveRegistrations(
            SaveDefinition definition, LockSchemaLayouts lockData, Func<Type, IKernelScheduler> resolveScheduler)
        {
            var entries = new (TypeRegistrationDefinition Registration, IKernelScheduler Scheduler, CurrentSchemaLayout Current)[definition.Registrations.Count];
            List<string> missing = null;
            for (int index = 0; index < entries.Length; index++)
            {
                var registration = definition.Registrations[index];
                var scheduler = resolveScheduler(registration.Type);
                if (scheduler == null)
                    (missing ??= new List<string>()).Add(registration.Type.FullName);
                entries[index] = (registration, scheduler, default);
            }
            if (missing != null)
            {
                missing.Sort(StringComparer.Ordinal);
                throw new InvalidOperationException($"No generated scheduler is registered for: {string.Join(", ", missing)}. " +
                    "Rebuild with the ECSave Source Generator and include its generated registration code.");
            }
            var usedKeys = new HashSet<ulong>();
            for (int i = 0; i < entries.Length; i++)
            {
                var (registration, scheduler, _) = entries[i];
                var layout = scheduler.Layout;
                if (!lockData.TryGetCurrent(layout.FullNameHash, out var current))
                    throw new InvalidOperationException($"No current lock entry was generated for '{registration.Type.FullName}'. Run schema update.");
                var declaredKind = registration.Kind switch
                {
                    RegisteredTypeKind.Component => TypeKind.Component,
                    RegisteredTypeKind.Buffer => TypeKind.Buffer,
                    RegisteredTypeKind.SharedComponent => TypeKind.SharedComponent,
                    RegisteredTypeKind.ChunkComponent => TypeKind.ChunkComponent,
                    _ => throw new ArgumentOutOfRangeException(nameof(registration.Kind)),
                };
                if (current.Kind != layout.Kind || current.Kind != declaredKind || current.SchemaHash != layout.SchemaHash)
                    throw new InvalidOperationException($"The current lock layout does not match '{registration.Type.FullName}'. Run schema update.");
                if (current.TypeKey == 0 || !usedKeys.Add(current.TypeKey))
                    throw new InvalidOperationException($"Invalid or duplicate TypeKey for '{registration.Type.FullName}'.");
                entries[i].Current = current;
            }
            Array.Sort(entries, (left, right) => left.Current.TypeKey.CompareTo(right.Current.TypeKey));
            return entries;
        }

        private static string FormatHash(Bytes16 hash) =>
            $"{BinaryPrimitives.ReverseEndianness(hash.Low):x16}{BinaryPrimitives.ReverseEndianness(hash.High):x16}";

        private static FilterDescriptor CompileFilter(EntityMatch match, List<int> indices)
        {
            var (allStart, allCount) = AppendIndices(match.AllTypes, indices);
            var (anyStart, anyCount) = AppendIndices(match.AnyTypes, indices);
            var (noneStart, noneCount) = AppendIndices(match.NoneTypes, indices);
            return new FilterDescriptor { AllStart = allStart, AllCount = allCount, AnyStart = anyStart, AnyCount = anyCount,
                NoneStart = noneStart, NoneCount = noneCount };
        }

        private static (int Start, int Count) AppendIndices(Type[] types, List<int> indices)
        {
            int start = indices.Count;
            var unique = new HashSet<int>();
            foreach (var type in types)
            {
                int index = EcsTypes.GetRuntimeTypeIndex(type);
                if (unique.Add(index)) indices.Add(index);
            }
            return (start, indices.Count - start);
        }

        private static NativeArray<T>.ReadOnly Copy<T>(BufferScope buffers, T[] source) where T : struct
        {
            var destination = buffers.AllocateArray<T>(source.Length, NativeArrayOptions.UninitializedMemory);
            destination.CopyFrom(source);
            return destination.AsReadOnly();
        }
    }
}
