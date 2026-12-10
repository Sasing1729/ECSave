using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using ECSave.Application.Diagnostics;
using ECSave.Application.Execution;
using ECSave.Codec;
using ECSave.Codec.Store;
using ECSave.Dod.Store;
using ECSave.EcsGateway.Managed;
using ECSave.Registration;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;

namespace ECSave.Application.Apply
{
    internal readonly struct LoadValueSection
    {
        internal readonly int RegistryIndex;
        internal readonly DecodeSectionView Source;
        internal readonly IKernelScheduler Scheduler;

        internal LoadValueSection(int registryIndex, in DecodeSectionView source, IKernelScheduler scheduler)
        {
            RegistryIndex = registryIndex;
            Source = source;
            Scheduler = scheduler;
        }
    }

    internal sealed class LoadValueApplyPlan
    {
        internal readonly IReadOnlyList<LoadValueSection> Sections;
        internal readonly NativeArray<Entity>.ReadOnly MappedEntities;
        internal readonly NativeArray<byte>.ReadOnly Exists;
        internal readonly FixedTypeRepairMode RepairMode;

        internal LoadValueApplyPlan(IReadOnlyList<LoadValueSection> sections, NativeArray<Entity>.ReadOnly mappedEntities,
            NativeArray<byte>.ReadOnly exists, FixedTypeRepairMode repairMode)
        {
            Sections = sections ?? throw new ArgumentNullException(nameof(sections));
            MappedEntities = mappedEntities;
            Exists = exists;
            RepairMode = repairMode;
        }
    }

    /// <summary>Captures original runtime values in A0 and applies the effective value sections in A4.</summary>
    internal sealed unsafe class ApplyComponentAndBufferValuesStep : IApplyStep
    {
        private readonly struct OriginalValue
        {
            internal readonly Entity Entity;
            internal readonly NativeArray<byte> Bytes;
            internal readonly bool Enabled;

            internal OriginalValue(Entity entity, NativeArray<byte> bytes, bool enabled)
            {
                Entity = entity;
                Bytes = bytes;
                Enabled = enabled;
            }
        }

        private sealed class SectionWork
        {
            internal LoadValueSection Input;
            internal TypeDescriptor Descriptor;
            internal ComponentType RuntimeType;
            internal NativeArray<EntityRefDescriptor>.ReadOnly References;
            internal NativeArray<RepairFieldCounter> Repairs;
            internal List<int> EntryIndices = new List<int>();
            internal List<OriginalValue> Originals = new List<OriginalValue>();
        }

        private readonly LoadValueApplyPlan _input;
        private readonly ApplyPlan _plan;
        private readonly SectionWork[] _sections;
        private UnsafeHashMap<Entity, int> _targetMap;
        private NativeArray<Entity> _resolved;
        private readonly NativeArray<ErrorRecord> _errorRecords;
        private readonly NativeArray<EntityRefWarningRecord> _warningRecords;
        private readonly NativeArray<int> _counters;
        private int _started;

        internal ApplyComponentAndBufferValuesStep(EntityManager manager, in ApplyPlan plan, in CompiledRegistryView registry,
            LoadValueApplyPlan input, BufferScope buffers)
        {
            if (!input.Exists.IsCreated || !input.MappedEntities.IsCreated || input.Exists.Length != input.MappedEntities.Length)
                throw new ArgumentException("The L4 entity mapping and existence table must have the same length.", nameof(input));
            _input = input;
            _plan = plan;
            _targetMap = buffers.OwnNative(new UnsafeHashMap<Entity, int>(plan.Entries.Length, Allocator.Persistent));
            _resolved = buffers.AllocateArray<Entity>(input.Exists.Length);
            _errorRecords = buffers.AllocateArray<ErrorRecord>(ErrorBuffer.Capacity, NativeArrayOptions.UninitializedMemory);
            _warningRecords = buffers.AllocateArray<EntityRefWarningRecord>(EntityRefWarningBuffer.Capacity, NativeArrayOptions.UninitializedMemory);
            _counters = buffers.AllocateArray<int>(5);
            var emptyRefs = buffers.AllocateArray<EntityRefDescriptor>(0).AsReadOnly();
            _sections = new SectionWork[input.Sections.Count];
            var seen = new HashSet<int>();
            for (int i = 0; i < _sections.Length; i++)
            {
                var section = input.Sections[i];
                if ((uint)section.RegistryIndex >= (uint)registry.TypeCount || !seen.Add(section.RegistryIndex))
                    throw new ArgumentException("A value section has an invalid or duplicate registry index.", nameof(input));
                var descriptor = registry.Types[section.RegistryIndex];
                var kind = descriptor.Kind;
                if ((kind != TypeKind.Component && kind != TypeKind.Buffer) || section.Scheduler?.Layout == null ||
                    section.Scheduler.Layout.Kind != kind || section.Source.Section.Kind != (ushort)(kind == TypeKind.Component
                        ? SectionKind.Component : SectionKind.Buffer))
                    throw new ArgumentException("A4 requires a matching Component or Buffer section and scheduler.", nameof(input));

                var work = new SectionWork
                {
                    Input = section,
                    Descriptor = descriptor,
                    RuntimeType = EcsTypes.GetLoadComponentType(kind, descriptor.TypeIndex),
                    References = descriptor.RefCount == 0 ? emptyRefs : CopyReferences(in registry, in descriptor, buffers),
                    Repairs = PrepareRepairs(section.Scheduler.Layout.Fields, descriptor.TypeIndex, buffers),
                };
                work.Descriptor.RefStart = 0;
                for (int entryIndex = 0; entryIndex < plan.Entries.Length; entryIndex++)
                {
                    var entry = plan.Entries[entryIndex];
                    if ((entry.Action != PlanAction.Update && entry.Action != PlanAction.Create) ||
                        !section.Source.TryFindRow(entry.EntityIndex, out _)) continue;
                    work.EntryIndices.Add(entryIndex);
                    if (entry.Action != PlanAction.Update ||
                        !EcsStructural.HasLoadType(manager, entry.Target, work.RuntimeType)) continue;
                    int length = EcsRemovedValues.Measure(manager, entry.Target, work.RuntimeType, descriptor.RuntimeSize);
                    var bytes = buffers.AllocateArray<byte>(length, NativeArrayOptions.UninitializedMemory);
                    bool enabled = EcsRemovedValues.Capture(manager, entry.Target, work.RuntimeType, descriptor.RuntimeSize, bytes);
                    work.Originals.Add(new OriginalValue(entry.Target, bytes, enabled));
                }
                _sections[i] = work;
            }
        }

        private static NativeArray<EntityRefDescriptor>.ReadOnly CopyReferences(in CompiledRegistryView registry,
            in TypeDescriptor descriptor, BufferScope buffers)
        {
            var references = buffers.AllocateArray<EntityRefDescriptor>(descriptor.RefCount);
            for (int i = 0; i < references.Length; i++) references[i] = registry.Refs[descriptor.RefStart + i];
            return references.AsReadOnly();
        }

        public StepResult Apply(ApplyContext context)
        {
            if (!ApplyTargetMap.TryBuild(in _plan, ref _targetMap, out int failedEntry))
                throw new InvalidOperationException($"A4 could not resolve the target for plan entry {failedEntry}.");
            for (int i = 0; i < _resolved.Length; i++)
            {
                var entity = _input.MappedEntities[i];
                if (_input.Exists[i] != 0 && entity != Entity.Null && EcsStructural.EntityExists(context.Manager, entity))
                    _resolved[i] = entity;
            }
            foreach (var entry in _plan.Entries)
            {
                if (entry.Action != PlanAction.Update && entry.Action != PlanAction.Create) continue;
                if ((uint)entry.EntityIndex >= (uint)_resolved.Length || _input.Exists[entry.EntityIndex] == 0 ||
                    !EcsStructural.EntityExists(context.Manager, entry.Target))
                    throw new InvalidOperationException("A4 requires a live target and a valid saved entity index.");
                _resolved[entry.EntityIndex] = entry.Target;
            }

            var counters = (int*)NativeArrayUnsafeUtility.GetUnsafePtr(_counters);
            var errors = new ErrorBuffer { Records = (ErrorRecord*)NativeArrayUnsafeUtility.GetUnsafePtr(_errorRecords),
                Count = counters, DroppedCount = counters + 1 };
            var warnings = new EntityRefWarningBuffer { Records = (EntityRefWarningRecord*)NativeArrayUnsafeUtility.GetUnsafePtr(_warningRecords),
                Count = counters + 2, DroppedCount = counters + 3 };
            foreach (var work in _sections)
            {
                foreach (int entryIndex in work.EntryIndices)
                    if (!EcsStructural.HasLoadType(context.Manager, _plan.Entries[entryIndex].Target, work.RuntimeType))
                        throw new InvalidOperationException("An A4 target lacks a required Component or Buffer.");

                using var query = EcsQueries.CreateValueApply(context.Manager, work.RuntimeType);
                var repairs = new RepairBuffer { Counters = (RepairFieldCounter*)NativeArrayUnsafeUtility.GetUnsafePtr(work.Repairs),
                    CounterCount = work.Repairs.Length, DroppedCount = counters + 4 };
                var decode = new DecodeContext
                {
                    Ecs = EcsApplyContext.Create(context.Manager, query, in context.Section),
                    Type = work.Descriptor,
                    Source = work.Input.Source,
                    References = work.References,
                    TargetEntityIndices = _targetMap.AsReadOnly(),
                    ReferenceTargets = new EntityRefTable(_resolved.AsReadOnly(), _input.Exists),
                    RepairMode = (FixedValueRepairPolicy)_input.RepairMode,
                    Errors = new ErrorWriter(&errors),
                    Repairs = new RepairWriter(&repairs),
                    ReferenceWarnings = new EntityRefWarningWriter(&warnings),
                };
                var args = new SectionArgs { TypeIndex = work.Descriptor.TypeIndex, SectionIndex = work.Input.RegistryIndex,
                    Count = checked((int)work.Input.Source.Section.Count), Context = &decode };
                _started++;
                work.Input.Scheduler.ScheduleDecode(in args, default).Complete();
                ReportRepairs(context.Diagnostics, work);
                if (errors.WrittenCount != 0) break;
            }
            ReportReferenceWarnings(context.Diagnostics, warnings);
            if (errors.WrittenCount == 0) return StepResult.Success;
            var error = _errorRecords[0];
            var code = (StoredErrorCode)error.Code;
            context.Diagnostics.AddDiagnostic(new DiagnosticItem(DiagnosticCode.Other,
                $"A4 failed with {code} for type {error.TypeIndex}, item {error.ItemIndex}.",
                "Review the affected saved value.", DiagnosticTarget.ForSection("A4")));
            return StepResult.Failed(FailureKind.ApplyFailed, code);
        }

        public void Undo(ApplyContext context)
        {
            Exception firstError = null;
            for (int i = _started - 1; i >= 0; i--)
            {
                var work = _sections[i];
                foreach (var original in work.Originals)
                {
                    try
                    {
                        if (!EcsStructural.HasLoadType(context.Manager, original.Entity, work.RuntimeType))
                            throw new InvalidOperationException("An A4 rollback target lost its original type.");
                        EcsRemovedValues.Restore(context.Manager, original.Entity, work.RuntimeType,
                            work.Descriptor.RuntimeSize, original.Bytes, original.Enabled);
                    }
                    catch (Exception error) { firstError ??= error; }
                }
            }
            if (firstError != null) ExceptionDispatchInfo.Capture(firstError).Throw();
        }

        private static NativeArray<RepairFieldCounter> PrepareRepairs(FieldLayout[] fields, int typeIndex, BufferScope buffers)
        {
            var indices = new List<int>();
            for (int i = 0; i < fields.Length; i++)
                if (fields[i].Code == FieldCode.FixedString || fields[i].Code == FieldCode.FixedList) indices.Add(i);
            var counters = buffers.AllocateArray<RepairFieldCounter>(indices.Count);
            for (int i = 0; i < indices.Count; i++) counters[i] = new RepairFieldCounter { TypeIndex = typeIndex, FieldIndex = indices[i] };
            return counters;
        }

        private static void ReportRepairs(IDiagnosticsSink diagnostics, SectionWork work)
        {
            var aggregator = new RepairAggregator();
            foreach (var counter in work.Repairs)
                if (counter.Count != 0)
                    aggregator.Add(work.Descriptor.TypeKey, work.Input.Scheduler.Layout.Fields[counter.FieldIndex].Path, counter.Count);
            foreach (var warning in aggregator.ToWarnings()) diagnostics.AddWarning(in warning);
        }

        private void ReportReferenceWarnings(IDiagnosticsSink diagnostics, EntityRefWarningBuffer warnings)
        {
            for (int i = 0; i < warnings.WrittenCount; i++)
            {
                var record = _warningRecords[i];
                diagnostics.AddWarning(new WarningItem(WarningCode.UnresolvedEntityReference, WarningSeverity.RecommendedFix,
                    $"Entity reference {record.ReferenceId} could not be resolved ({record.Failure}).",
                    $"Type {record.TypeIndex}, reference {record.RefOrdinal}, entity index {record.SourceEntityIndex}", "Review the referenced entity."));
            }
            if (warnings.Dropped != 0)
                diagnostics.AddWarning(new WarningItem(WarningCode.UnresolvedEntityReference, WarningSeverity.RecommendedFix,
                    $"{warnings.Dropped} additional unresolved entity references were omitted.", "Entity references", "Review the referenced entities."));
        }
    }
}
