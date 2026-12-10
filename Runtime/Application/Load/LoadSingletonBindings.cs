using System;
using System.Collections.Generic;
using ECSave.Application.Diagnostics;
using ECSave.Application.Pipeline;
using ECSave.Application.Registry;
using ECSave.Codec.Format;
using ECSave.Dod.Store;
using ECSave.Dod.Validation;
using ECSave.EcsGateway.Managed;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;

namespace ECSave.Application.Load
{
    internal sealed class LoadSingletonBindings
    {
        internal readonly int EntityIndex;
        private readonly ulong[] _typeKeys;
        private readonly Bytes16 _signature;

        internal LoadSingletonBindings(int entityIndex, ulong[] typeKeys, Bytes16 signature)
        {
            EntityIndex = entityIndex;
            _typeKeys = typeKeys;
            _signature = signature;
        }

        internal LoadSingletonBindings WithApprovedCondition(in CompiledRegistryView registry,
            IReadOnlyList<SingletonConditionApproval> approvals, string scope)
        {
            if (string.IsNullOrEmpty(scope) || approvals.Count == 0 ||
                !SingletonRestoreSignature.TryForGroup(_typeKeys, in registry, out var current) || current == _signature)
                return this;
            foreach (var approval in approvals)
                if (approval.Scope == scope && approval.Saved == _signature && approval.Current == current)
                    return new LoadSingletonBindings(EntityIndex, _typeKeys, current);
            return this;
        }

        internal bool IncludesType(ulong key) => Array.BinarySearch(_typeKeys, key) >= 0;

        internal SingletonConditionApproval DescribeConditionChange(in CompiledRegistryView registry, string scope, out string[] typeNames)
        {
            if (!SingletonRestoreSignature.TryForGroup(_typeKeys, in registry, out var current))
                throw new InvalidOperationException("The saved group no longer has the same registered singleton components.");
            if (current == _signature)
                throw new InvalidOperationException("The saved group already uses the current restore conditions.");
            typeNames = new string[_typeKeys.Length];
            for (int i = 0; i < _typeKeys.Length; i++)
            {
                registry.TryFindByTypeKey(_typeKeys[i], out int index);
                typeNames[i] = EcsTypes.GetRuntimeTypeName(registry.Types[index].TypeIndex);
            }
            return new SingletonConditionApproval(scope, _signature, current);
        }

        internal static unsafe LoadSingletonBindings[] Read(in SaveDataView data)
        {
            foreach (var section in data.Sections)
            {
                if (section.Kind != (ushort)SectionKind.SingletonBindings) continue;
                var bytes = data.ReadBytes(section.PayloadOffset, section.Length);
                byte* payload = (byte*)bytes.GetUnsafeReadOnlyPtr();
                if (!SingletonBindingsFormat.TryReadHeader(payload, bytes.Length, out uint count))
                    throw new PipelineFailureException(StoredErrorCode.SectionMalformed);
                var groups = new LoadSingletonBindings[count];
                int cursor = SingletonBindingsFormat.HeaderSize;
                for (int group = 0; group < groups.Length; group++)
                {
                    if (!SingletonBindingsFormat.TryReadGroup(payload, bytes.Length, ref cursor,
                            out uint entityIndex, out uint typeCount, out int keysOffset, out var signature))
                        throw new PipelineFailureException(StoredErrorCode.SectionMalformed);
                    var keys = new ulong[typeCount];
                    for (int i = 0; i < keys.Length; i++)
                        keys[i] = CanonicalFormat.ReadU64(payload + keysOffset + i * SingletonBindingsFormat.TypeKeySize);
                    groups[group] = new LoadSingletonBindings(checked((int)entityIndex), keys, signature);
                }
                if (cursor != bytes.Length) throw new PipelineFailureException(StoredErrorCode.SectionMalformed);
                return groups;
            }
            return Array.Empty<LoadSingletonBindings>();
        }

        internal static void RequireRecordedBindings(in SaveDataView data, in CompiledRegistryView registry,
            LoadSingletonBindings[] groups, IDiagnosticsSink diagnostics)
        {
            HashSet<ulong> recorded = null;
            foreach (var section in data.Sections)
            {
                if (section.Kind != (ushort)SectionKind.Component || section.Count == 0 ||
                    !registry.TryFindByTypeKey(section.TypeKey, out int index) ||
                    !registry.Types[index].RestoreToExistingSingleton) continue;

                if (recorded == null)
                {
                    recorded = new HashSet<ulong>();
                    foreach (var group in groups)
                        foreach (ulong key in group._typeKeys) recorded.Add(key);
                }

                if (recorded.Contains(section.TypeKey)) continue;
                string name = EcsTypes.GetRuntimeTypeName(registry.Types[index].TypeIndex);
                bool legacy = data.Header.FormatVersion < SaveFormatConstants.ExistingSingletonFormatVersion;
                string message = legacy
                    ? $"Game data version {data.Header.GameDataVersion} has {section.Count} saved rows for '{name}' without a singleton binding."
                    : $"The save has values for '{name}' without a recorded singleton binding.";
                string fix = legacy && section.Count > 1
                    ? "Specify an explicit migration for these rows."
                    : "Review the restoration migration for this save in Save Schema.";
                diagnostics.AddDiagnostic(new DiagnosticItem(DiagnosticCode.InvalidMapping,
                    message, fix, DiagnosticTarget.ForType(name)));
                throw new PipelineFailureException(StoredErrorCode.MappingInvalid);
            }
        }

        internal Entity Resolve(EntityManager manager, in CompiledRegistryView registry,
            in StoredPersistentId savedId, Entity persistentTarget, IDiagnosticsSink diagnostics)
        {
            if (persistentTarget == Entity.Null)
            {
                if (savedId.IsValid && savedId.Kind != StoredPersistentIdKind.AutoAssigned)
                    throw Fail(in registry, diagnostics, "The saved persistent identity has no target.",
                        "Make its explicit or Base Source target available before loading.");
                if (!SingletonRestoreSignature.TryForGroup(_typeKeys, in registry, out var current) ||
                    current != _signature)
                    throw Fail(in registry, diagnostics, "The singleton restore conditions differ from the save.",
                        "Review the group and its migration in Save Schema.");
            }

            Entity target = persistentTarget;
            foreach (ulong key in _typeKeys)
            {
                if (!registry.TryFindByTypeKey(key, out int index) || !registry.Types[index].RestoreToExistingSingleton)
                    throw Fail(in registry, diagnostics, "A singleton registration from the save is missing.",
                        "Review the group and its migration in Save Schema.");
                var type = registry.Types[index];
                int count = RegisteredTypeQueries.ResolveSingletonCandidate(manager, in registry, in type, out var candidate);
                if (count != 1)
                    throw Fail(in registry, diagnostics,
                        $"'{EcsTypes.GetRuntimeTypeName(type.TypeIndex)}' matches {count} entities. Exactly one is required.",
                        count == 0 ? "Load the required scene or create the target, then retry." : "Review the registration filter.");
                if (target != Entity.Null && target != candidate)
                    throw Fail(in registry, diagnostics, "The singleton registrations and persistent identity disagree on the target.",
                        "Review the registration filters and existing identities.");
                target = candidate;
            }
            if (target == Entity.Null) throw new PipelineFailureException(StoredErrorCode.SectionMalformed);
            return target;
        }

        private PipelineFailureException Fail(in CompiledRegistryView registry, IDiagnosticsSink diagnostics, string reason, string fix)
        {
            var names = new string[_typeKeys.Length];
            for (int i = 0; i < names.Length; i++)
                names[i] = registry.TryFindByTypeKey(_typeKeys[i], out int index)
                    ? EcsTypes.GetRuntimeTypeName(registry.Types[index].TypeIndex)
                    : _typeKeys[i].ToString("X16");
            diagnostics.AddDiagnostic(new DiagnosticItem(DiagnosticCode.InvalidMapping, reason, fix,
                DiagnosticTarget.ForType(string.Join(", ", names))));
            return new PipelineFailureException(StoredErrorCode.MappingInvalid);
        }
    }
}
