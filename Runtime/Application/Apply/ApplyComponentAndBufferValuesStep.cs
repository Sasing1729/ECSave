using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using ECSave.Application.Diagnostics;
using ECSave.Application.Execution;
using ECSave.Codec;
using ECSave.Codec.Store;
using ECSave.Dod.Jobs;
using ECSave.Dod.Store;
using ECSave.EcsGateway.Managed;
using ECSave.EcsGateway.Unmanaged;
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
        internal readonly UnsafeHashMap<Entity, int>.ReadOnly CompleteUpdateTargets;

        internal LoadValueApplyPlan(IReadOnlyList<LoadValueSection> sections, NativeArray<Entity>.ReadOnly mappedEntities,
            NativeArray<byte>.ReadOnly exists, FixedTypeRepairMode repairMode,
            UnsafeHashMap<Entity, int>.ReadOnly completeUpdateTargets = default)
        {
            Sections = sections ?? throw new ArgumentNullException(nameof(sections));
            MappedEntities = mappedEntities;
            Exists = exists;
            RepairMode = repairMode;
            CompleteUpdateTargets = completeUpdateTargets;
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
            internal NativeList<int> EntryIndices;
            internal int Count => EntryIndices.IsCreated ? EntryIndices.Length : checked((int)Input.Source.Section.Count);
            internal int EntryAt(int index) => EntryIndices.IsCreated ? EntryIndices[index] : index;
            internal NativeList<OriginalValue> Originals;
            internal NativeArray<byte> OriginalBytes;
            internal NativeArray<byte> OriginalStates;
            internal NativeArray<Entity> OriginalTargets;
        }

        private readonly LoadValueApplyPlan _input;
        private readonly ApplyPlan _plan;
        private readonly SectionWork[] _sections;
        private UnsafeHashMap<Entity, int> _targetMap;
        private UnsafeHashMap<Entity, int>.ReadOnly Targets =>
            _input.CompleteUpdateTargets.IsCreated ? _input.CompleteUpdateTargets : _targetMap.AsReadOnly();
        private NativeArray<Entity> _resolved;
        private readonly NativeArray<ErrorRecord> _errorRecords;
        private readonly NativeArray<EntityRefWarningRecord> _warningRecords;
        private readonly NativeArray<int> _counters;
        private int _started;
        internal bool HasCompleteUpdateBackup { get; private set; }

        internal ApplyComponentAndBufferValuesStep(EntityManager manager, in ApplyPlan plan, in CompiledRegistryView registry,
            LoadValueApplyPlan input, BufferScope buffers)
        {
            using var timing = LoadApplyRunner.BackupValues.Auto();
            if (!input.Exists.IsCreated || !input.MappedEntities.IsCreated || input.Exists.Length != input.MappedEntities.Length)
                throw new ArgumentException("The L4 entity mapping and existence table must have the same length.", nameof(input));
            _input = input;
            _plan = plan;
            if (input.CompleteUpdateTargets.IsCreated)
            {
                if (input.CompleteUpdateTargets.Count != plan.Entries.Length || input.Exists.Length != plan.Entries.Length)
                    throw new InvalidOperationException("The prepared target count changed before backup.");
                for (int i = 0; i < plan.Entries.Length; i++)
                {
                    var entry = plan.Entries[i];
                    if (entry.Action != PlanAction.Update || entry.EntityIndex != i || input.Exists[i] == 0 ||
                        !input.CompleteUpdateTargets.TryGetValue(entry.Target, out int index) || index != i)
                        throw new InvalidOperationException("The prepared update target changed before backup.");
                }
            }
            else _targetMap = buffers.OwnNative(new UnsafeHashMap<Entity, int>(plan.Entries.Length, Allocator.Persistent));
            _resolved = buffers.AllocateArray<Entity>(input.Exists.Length);
            _errorRecords = buffers.AllocateArray<ErrorRecord>(ErrorBuffer.Capacity, NativeArrayOptions.UninitializedMemory);
            _warningRecords = buffers.AllocateArray<EntityRefWarningRecord>(EntityRefWarningBuffer.Capacity, NativeArrayOptions.UninitializedMemory);
            _counters = buffers.AllocateArray<int>(5);
            var emptyRefs = buffers.AllocateArray<EntityRefDescriptor>(0).AsReadOnly();
            _sections = new SectionWork[input.Sections.Count];
            HasCompleteUpdateBackup = input.CompleteUpdateTargets.IsCreated && _sections.Length != 0;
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
                if (!input.CompleteUpdateTargets.IsCreated)
                {
                    work.EntryIndices = buffers.AllocateList<int>(Math.Min(plan.Entries.Length, checked((int)section.Source.Section.Count)));
                    for (int entryIndex = 0; entryIndex < plan.Entries.Length; entryIndex++)
                    {
                        var entry = plan.Entries[entryIndex];
                        if ((entry.Action != PlanAction.Update && entry.Action != PlanAction.Create) ||
                            !section.Source.TryFindRow(entry.EntityIndex, out _)) continue;
                        work.EntryIndices.Add(entryIndex);
                    }
                }
                else if (work.Count != plan.Entries.Length) throw new InvalidOperationException("Incomplete value section.");
                CaptureOriginals(manager, work, buffers);
                _sections[i] = work;
            }
        }

        private void CaptureOriginals(EntityManager manager, SectionWork work, BufferScope buffers)
        {
            int stride = work.Descriptor.RuntimeSize;
            int count = work.Count;
            if (work.Descriptor.Kind == TypeKind.Component && count >= 128 && stride > 0 && (long)count * stride <= int.MaxValue)
            {
                if (!_input.CompleteUpdateTargets.IsCreated)
                {
                    _targetMap.Clear();
                    for (int i = 0; i < count; i++)
                    {
                        var entry = _plan.Entries[work.EntryAt(i)];
                        if (entry.Action == PlanAction.Update && !_targetMap.TryAdd(entry.Target, i))
                            throw new InvalidOperationException("Duplicate component backup target.");
                    }
                    if (_targetMap.Count == 0) return;
                }
                work.OriginalBytes = buffers.AllocateArray<byte>(count * stride, NativeArrayOptions.UninitializedMemory);
                work.OriginalStates = buffers.AllocateArray<byte>(count);
                work.OriginalTargets = buffers.AllocateArray<Entity>(count, NativeArrayOptions.UninitializedMemory);
                using var query = EcsQueries.CreateValueApply(manager, work.RuntimeType);
                var capture = new CaptureOriginalComponentsJob
                {
                    Destinations = Targets,
                    Access = EcsTypes.GetValueReadAccess(manager, work.Descriptor.Kind, work.Descriptor.TypeIndex),
                    Stride = stride, Values = work.OriginalBytes, States = work.OriginalStates, OriginalTargets = work.OriginalTargets
                };
                ChunkJob<CaptureOriginalComponentsJob>.ScheduleParallel(query, EcsTypes.GetEntityTypeHandle(manager), capture, default).Complete();
            }

            NativeArray<byte> page = default;
            int offset = 0;
            for (int i = 0; i < count; i++)
            {
                if (work.OriginalStates.IsCreated && work.OriginalStates[i] != 0) continue;
                var entry = _plan.Entries[work.EntryAt(i)];
                if (entry.Action != PlanAction.Update || !EcsStructural.HasLoadType(manager, entry.Target, work.RuntimeType))
                {
                    HasCompleteUpdateBackup = false;
                    continue;
                }
                int length = EcsRemovedValues.Measure(manager, entry.Target, work.RuntimeType, stride);
                if (!work.Originals.IsCreated) work.Originals = buffers.AllocateList<OriginalValue>(count - i);
                if (!page.IsCreated || length > page.Length - offset)
                {
                    const int pageLimit = 64 * 1024;
                    int capacity = (int)Math.Min(pageLimit, (long)(count - i) * Math.Max(length, stride));
                    page = buffers.AllocateArray<byte>(Math.Max(length, capacity), NativeArrayOptions.UninitializedMemory);
                    offset = 0;
                }
                var bytes = page.GetSubArray(offset, length);
                offset += length;
                bool enabled = EcsRemovedValues.Capture(manager, entry.Target, work.RuntimeType, stride, bytes);
                work.Originals.Add(new OriginalValue(entry.Target, bytes, enabled));
            }
        }

        private static NativeArray<EntityRefDescriptor>.ReadOnly CopyReferences(in CompiledRegistryView registry,
            in TypeDescriptor descriptor, BufferScope buffers)
        {
            var references = buffers.AllocateArray<EntityRefDescriptor>(descriptor.RefCount);
            for (int i = 0; i < references.Length; i++) references[i] = registry.Refs[descriptor.RefStart + i];
            return references.AsReadOnly();
        }

        private SectionWork ResolveTargets(EntityManager manager)
        {
            if (!_input.CompleteUpdateTargets.IsCreated && !ApplyTargetMap.TryBuild(in _plan, ref _targetMap, out int failedEntry))
                throw new InvalidOperationException($"A4 could not resolve the target for plan entry {failedEntry}.");
            int count = _resolved.Length;
            if (count >= 128 && count == _plan.Entries.Length && count == Targets.Count &&
                _sections.Length > 0 && _sections[0].Count == count && HasOrderedTargets())
            {
                var section = _sections[0];
                using var query = EcsQueries.CreateValueApply(manager, section.RuntimeType);
                var resolve = new ResolveValueTargetsJob { Targets = Targets, Resolved = _resolved };
                ChunkJob<ResolveValueTargetsJob>.ScheduleParallel(query, EcsTypes.GetEntityTypeHandle(manager), resolve, default).Complete();
                for (int i = 0; i < count; i++)
                {
                    if (_resolved[i] == Entity.Null || _resolved[i] != _plan.Entries[i].Target)
                        throw new InvalidOperationException("An A4 target is missing or lacks the required Component or Buffer.");
                }
                return section;
            }
            ResolveIndividualTargets(manager);
            return null;
        }

        private bool HasOrderedTargets()
        {
            for (int i = 0; i < _plan.Entries.Length; i++)
            {
                var entry = _plan.Entries[i];
                if (entry.EntityIndex != i || _input.Exists[i] == 0 || entry.Action != PlanAction.Update)
                {
                    if (_input.CompleteUpdateTargets.IsCreated)
                        throw new InvalidOperationException("The prepared update plan changed before A4.");
                    return false;
                }
            }
            return true;
        }

        private void ResolveIndividualTargets(EntityManager manager)
        {
            for (int i = 0; i < _resolved.Length; i++)
            {
                var entity = _input.MappedEntities[i];
                if (_input.Exists[i] != 0 && entity != Entity.Null && EcsStructural.EntityExists(manager, entity))
                    _resolved[i] = entity;
            }
            foreach (var entry in _plan.Entries)
            {
                if (entry.Action != PlanAction.Update && entry.Action != PlanAction.Create) continue;
                if ((uint)entry.EntityIndex >= (uint)_resolved.Length || _input.Exists[entry.EntityIndex] == 0 ||
                    !EcsStructural.EntityExists(manager, entry.Target))
                    throw new InvalidOperationException("A4 requires a live target and a valid saved entity index.");
                _resolved[entry.EntityIndex] = entry.Target;
            }
        }

        public StepResult Apply(ApplyContext context)
        {
            using var timing = LoadApplyRunner.WriteValues.Auto();
            var verified = ResolveTargets(context.Manager);
            var counters = (int*)NativeArrayUnsafeUtility.GetUnsafePtr(_counters);
            var errors = new ErrorBuffer { Records = (ErrorRecord*)NativeArrayUnsafeUtility.GetUnsafePtr(_errorRecords),
                Count = counters, DroppedCount = counters + 1 };
            var warnings = new EntityRefWarningBuffer { Records = (EntityRefWarningRecord*)NativeArrayUnsafeUtility.GetUnsafePtr(_warningRecords),
                Count = counters + 2, DroppedCount = counters + 3 };
            foreach (var work in _sections)
            {
                if (work != verified)
                {
                    for (int i = 0; i < work.Count; i++)
                        if (!EcsStructural.HasLoadType(context.Manager, _plan.Entries[work.EntryAt(i)].Target, work.RuntimeType))
                            throw new InvalidOperationException("An A4 target lacks a required Component or Buffer.");
                }

                using var query = EcsQueries.CreateValueApply(context.Manager, work.RuntimeType);
                var repairs = new RepairBuffer { Counters = (RepairFieldCounter*)NativeArrayUnsafeUtility.GetUnsafePtr(work.Repairs),
                    CounterCount = work.Repairs.Length, DroppedCount = counters + 4 };
                var decode = new DecodeContext
                {
                    Ecs = EcsApplyContext.Create(context.Manager, query, in context.Section),
                    Type = work.Descriptor,
                    Source = work.Input.Source,
                    References = work.References,
                    TargetEntityIndices = Targets,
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
                foreach (var original in OriginalValues(work))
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

        private IEnumerable<OriginalValue> OriginalValues(SectionWork work)
        {
            if (work.Originals.IsCreated)
                for (int i = 0; i < work.Originals.Length; i++) yield return work.Originals[i];
            if (!work.OriginalStates.IsCreated) yield break;
            int stride = work.Descriptor.RuntimeSize;
            for (int i = 0; i < work.Count; i++)
            {
                byte state = work.OriginalStates[i];
                if (state == 0) continue;
                yield return new OriginalValue(work.OriginalTargets[i],
                    work.OriginalBytes.GetSubArray(i * stride, stride), state == CaptureOriginalComponentsJob.Enabled);
            }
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
