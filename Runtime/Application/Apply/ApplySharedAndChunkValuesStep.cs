using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using ECSave.Application.Diagnostics;
using ECSave.Application.Execution;
using ECSave.Dod.Store;
using ECSave.EcsGateway.Managed;
using ECSave.EcsGateway.Unmanaged;
using ECSave.Registration;
using Unity.Collections;
using Unity.Entities;

namespace ECSave.Application.Apply
{
    /// <summary>One precomputed batch of SharedComponent target entities using the same value.</summary>
    internal readonly struct SharedValueBatch
    {
        internal readonly IGroupedValueWriter Writer;
        internal readonly NativeArray<Entity> Targets;
        internal readonly NativeArray<byte> Values;
        internal readonly int ValueIndex, ValueStride;
        private readonly NativeArray<PlanEntry> _entries;
        private readonly NativeArray<int> _entryIndices;

        internal SharedValueBatch(IGroupedValueWriter writer, NativeArray<Entity> targets, NativeArray<byte> values,
            int valueIndex, int valueStride)
        {
            Writer = writer;
            Targets = targets;
            Values = values;
            ValueIndex = valueIndex;
            ValueStride = valueStride;
            _entries = default;
            _entryIndices = default;
        }

        internal SharedValueBatch(IGroupedValueWriter writer, NativeArray<PlanEntry> entries,
            NativeArray<int> entryIndices, NativeArray<byte> values, int valueIndex, int valueStride, BufferScope buffers)
            : this(writer, buffers.AllocateArray<Entity>(entryIndices.Length), values, valueIndex, valueStride)
        {
            _entries = entries;
            _entryIndices = entryIndices;
        }

        internal void Write(EntityManager manager, in ApplySection section)
        {
            if (_entryIndices.IsCreated)
            {
                var targets = Targets;
                for (int i = 0; i < targets.Length; i++)
                    targets[i] = ApplyPlan.ResolveValueTarget(_entries, _entryIndices[i]);
            }
            var args = new GroupedValueWriteArgs(manager, in section, Targets, Values, ValueIndex, ValueStride);
            Writer.Write(in args);
        }
    }

    internal struct SavedChunkMember
    {
        public Entity Entity;
        public int GroupIndex;
        public int PlanEntryIndex;
    }

    /// <summary>Prepared rows and scratch for one Chunk Component type. Buffers belong to the load operation.</summary>
    internal sealed class ChunkValueApply
    {
        private struct Choice
        {
            public int GroupIndex, MatchedMembers;
            public bool Merged;
        }

        private readonly string _typeName;
        private readonly IGroupedValueWriter _writer;
        private readonly NativeArray<byte> _values;
        private readonly int _stride;
        private NativeParallelHashMap<ArchetypeChunk, Choice> _choices;
        private NativeList<ArchetypeChunk> _order;
        private readonly NativeArray<SavedChunkMember> _members;
        private readonly NativeArray<PlanEntry> _entries;
        private NativeParallelHashMap<int, ArchetypeChunk> _undoGroups;
        private int _memberCount;
        private readonly int? _undoTypeIndex;
        internal bool WriteAttempted { get; private set; }

        internal ChunkValueApply(string typeName, IGroupedValueWriter writer, NativeArray<byte> values,
            int stride, int groupCount, NativeArray<SavedChunkMember> members, BufferScope buffers,
            NativeArray<PlanEntry> entries = default)
            : this(typeName, writer, values, stride, groupCount, members, members.Length, buffers, entries: entries)
        {
            if (entries.IsCreated)
            {
                using var uniqueEntries = new NativeParallelHashSet<int>(members.Length, Allocator.Temp);
                foreach (var member in members)
                    if ((uint)member.PlanEntryIndex >= (uint)entries.Length || (uint)member.GroupIndex >= (uint)groupCount ||
                        !uniqueEntries.Add(member.PlanEntryIndex))
                        throw new ArgumentException("A chunk member must map to one valid saved group and plan entry.", nameof(members));
                return;
            }
            using var uniqueMembers = new NativeParallelHashSet<Entity>(members.Length, Allocator.Temp);
            foreach (var member in members)
            {
                if (member.Entity == Entity.Null || (uint)member.GroupIndex >= (uint)groupCount ||
                    !uniqueMembers.Add(member.Entity))
                    throw new ArgumentException("A chunk member must map to one valid saved group.", nameof(members));
            }
        }

        private ChunkValueApply(string typeName, IGroupedValueWriter writer, NativeArray<byte> values,
            int stride, int groupCount, NativeArray<SavedChunkMember> members, int memberCount, BufferScope buffers,
            int? undoTypeIndex = null, NativeArray<PlanEntry> entries = default)
        {
            if (writer == null) throw new ArgumentNullException(nameof(writer));
            if (stride < 0 || groupCount < 0 || !members.IsCreated ||
                (stride > 0 && (!values.IsCreated || (long)stride * groupCount > values.Length)))
                throw new ArgumentException("Invalid staged chunk values.");

            _typeName = typeName;
            _writer = writer;
            _values = values;
            _stride = stride;
            _members = members;
            _entries = entries;
            _memberCount = memberCount;
            _undoTypeIndex = undoTypeIndex;
            _choices = buffers.OwnNative(new NativeParallelHashMap<ArchetypeChunk, Choice>(members.Length, Allocator.Persistent));
            _order = buffers.AllocateList<ArchetypeChunk>(members.Length);
            _undoGroups = buffers.OwnNative(new NativeParallelHashMap<int, ArchetypeChunk>(members.Length, Allocator.Persistent));
        }

        internal ChunkBackup ReserveBackup(IChunkValueReader reader, int typeIndex, int maxMembers, BufferScope buffers)
        {
            return ReserveBackup(_typeName, _writer, reader, typeIndex, _stride, _memberCount, maxMembers, buffers);
        }

        internal static ChunkBackup ReserveBackup(string typeName, IGroupedValueWriter writer, IChunkValueReader reader,
            int typeIndex, int stride, int maxGroups, int maxMembers, BufferScope buffers)
        {
            if (reader == null) throw new ArgumentNullException(nameof(reader));
            var values = buffers.AllocateArray<byte>(checked(stride * maxGroups));
            var members = buffers.AllocateArray<SavedChunkMember>(maxMembers);
            var restore = new ChunkValueApply(typeName, writer, values, stride, maxGroups, members, 0, buffers, typeIndex);
            return new ChunkBackup(reader, restore, maxGroups);
        }

        internal sealed class ChunkBackup
        {
            private readonly IChunkValueReader _reader;
            private readonly ChunkValueApply _restore;
            private readonly int _maxGroups;
            private int _groupCount;
            internal ChunkValueApply UndoPlan => _restore;

            internal ChunkBackup(IChunkValueReader reader, ChunkValueApply restore, int maxGroups)
            {
                _reader = reader;
                _restore = restore;
                _maxGroups = maxGroups;
            }

            internal void Record(EntityManager manager, ArchetypeChunk chunk)
            {
                var members = EcsStructural.GetApplyChunkMembers(manager, chunk);
                int start = _restore._memberCount;
                if (_groupCount >= _maxGroups || members.Length > _restore._members.Length - start)
                    throw new InvalidOperationException("The reserved Chunk Component backup capacity was exceeded.");

                var args = new ChunkValueReadArgs(manager, chunk, _restore._values, _groupCount, _restore._stride);
                _reader.Read(in args);
                var savedMembers = _restore._members;
                for (int i = 0; i < members.Length; i++)
                    savedMembers[start + i] = new SavedChunkMember { Entity = members[i], GroupIndex = _groupCount };
                _restore._memberCount += members.Length;
                _groupCount++;
            }

            internal bool Restore(EntityManager manager, in ApplySection section) =>
                _restore.Apply(manager, in section, default, null, undo: true);
        }

        internal bool Apply(EntityManager manager, in ApplySection section,
            NativeParallelHashSet<Entity> deletions, IDiagnosticsSink diagnostics, bool undo = false,
            ChunkBackup backup = null)
        {
            WriteAttempted = false;
            bool rollbackLimited = false;
            _choices.Clear();
            _order.Clear();
            if (undo) _undoGroups.Clear();
            bool checkChunkType = undo && _undoTypeIndex.HasValue;
            var undoType = checkChunkType
                ? EcsTypes.GetChunkPresenceHandle(manager, _undoTypeIndex.Value)
                : default;
            for (int i = 0; i < _memberCount; i++)
            {
                var member = _members[i];
                var entity = _entries.IsCreated ? ApplyPlan.ResolveValueTarget(_entries, member.PlanEntryIndex) : member.Entity;
                if (deletions.IsCreated && deletions.Contains(entity)) continue;
                if (undo && !EcsStructural.EntityExists(manager, entity))
                {
                    rollbackLimited = true;
                    continue;
                }
                var chunk = EcsStructural.GetApplyChunk(manager, entity);
                if (checkChunkType && !EcsStructural.HasChunkType(chunk, ref undoType))
                {
                    rollbackLimited = true;
                    continue;
                }
                if (undo && !_undoGroups.TryAdd(member.GroupIndex, chunk) &&
                    !EcsStructural.IsSameChunk(_undoGroups[member.GroupIndex], chunk))
                    rollbackLimited = true;
                if (_choices.TryGetValue(chunk, out var choice))
                {
                    choice.Merged |= member.GroupIndex != choice.GroupIndex;
                    choice.GroupIndex = Math.Min(choice.GroupIndex, member.GroupIndex);
                    choice.MatchedMembers++;
                }
                else
                {
                    _order.AddNoResize(chunk);
                    choice = new Choice { GroupIndex = member.GroupIndex, MatchedMembers = 1 };
                }
                _choices[chunk] = choice;
            }

            foreach (var chunk in _order)
            {
                var choice = _choices[chunk];
                bool merged = choice.Merged || HasUnrestoredMember(manager, chunk, choice.MatchedMembers, deletions);
                var args = new GroupedValueWriteArgs(manager, in section, chunk, _values, choice.GroupIndex, _stride);
                backup?.Record(manager, chunk);
                WriteAttempted = true;
                _writer.Write(in args);
                if (merged && undo) rollbackLimited = true;
                else if (merged)
                    diagnostics.AddWarning(new WarningItem(WarningCode.ChunkComponentMerged,
                        WarningSeverity.RecommendedFix, "The earliest saved group supplied the merged chunk value.",
                        _typeName, "Review the merged Chunk Component value."));
            }

            return rollbackLimited;
        }

        internal void ReportRollbackLimit(IDiagnosticsSink diagnostics) =>
            diagnostics.AddDiagnostic(new DiagnosticItem(DiagnosticCode.ChunkComponentRollbackLimit,
                "The current chunk membership differs from the membership captured before applying.",
                "Check the restored Chunk Component value.", DiagnosticTarget.ForType(_typeName)));

        private static bool HasUnrestoredMember(EntityManager manager, ArchetypeChunk chunk, int matchedMembers,
            NativeParallelHashSet<Entity> deletions)
        {
            int remaining = EcsQueries.CountChunkEntities(chunk);
            if (remaining == matchedMembers || !deletions.IsCreated) return remaining != matchedMembers;

            var members = EcsStructural.GetApplyChunkMembers(manager, chunk);
            foreach (var entity in members)
                if (deletions.Contains(entity)) remaining--;
            return remaining != matchedMembers;
        }
    }

    internal readonly struct SharedValueChange
    {
        internal readonly SharedValueBatch Forward;
        internal readonly IReadOnlyList<SharedValueBatch> Undo;

        internal SharedValueChange(SharedValueBatch forward, IReadOnlyList<SharedValueBatch> undo)
        {
            Forward = forward;
            Undo = undo ?? throw new ArgumentNullException(nameof(undo));
        }
    }

    /// <summary>A6 writes and their inverse operations in the post-structural layout.</summary>
    internal sealed class ApplySharedAndChunkValuesStep : IApplyStep
    {
        private readonly IReadOnlyList<SharedValueChange> _shared;
        private readonly IReadOnlyList<ChunkValueApply> _chunks;
        private readonly IReadOnlyList<ChunkValueApply.ChunkBackup> _chunkBackups;
        private int _sharedStarted, _chunksStarted;
        private bool _applied;
        private readonly NativeParallelHashSet<Entity> _deletions;

        internal ApplySharedAndChunkValuesStep(IReadOnlyList<SharedValueChange> shared,
            IReadOnlyList<ChunkValueApply> chunks,
            IReadOnlyList<ChunkValueApply.ChunkBackup> chunkBackups,
            NativeParallelHashSet<Entity> deletions = default)
        {
            if (chunks.Count != chunkBackups.Count)
                throw new ArgumentException("Each Chunk type requires an A6 backup.");
            for (int i = 0; i < chunkBackups.Count; i++)
                if (chunkBackups[i] == null) throw new ArgumentException("A Chunk backup is missing.", nameof(chunkBackups));
            _shared = shared;
            _chunks = chunks;
            _chunkBackups = chunkBackups;
            _deletions = deletions;
        }

        StepResult IApplyStep.Apply(ApplyContext context)
        {
            Apply(context.Manager, in context.Section, _deletions, context.Diagnostics);
            return StepResult.Success;
        }

        void IApplyStep.Undo(ApplyContext context) =>
            Undo(context.Manager, in context.Section, context.Diagnostics);

        internal void Apply(EntityManager manager, in ApplySection section,
            NativeParallelHashSet<Entity> deletions, IDiagnosticsSink diagnostics)
        {
            if (_applied) throw new InvalidOperationException("This grouped apply step has already started.");
            _applied = true;
            for (int i = 0; i < _shared.Count; i++)
            {
                _sharedStarted = i + 1;
                _shared[i].Forward.Write(manager, in section);
            }
            for (int i = 0; i < _chunks.Count; i++)
            {
                _chunksStarted = i + 1;
                _chunks[i].Apply(manager, in section, deletions, diagnostics, backup: _chunkBackups[i]);
            }
        }

        internal void Undo(EntityManager manager, in ApplySection section, IDiagnosticsSink diagnostics)
        {
            Exception firstFailure = null;
            // Restore A6 values before moving the entities back to their original Shared values.
            for (int i = _chunksStarted - 1; i >= 0; i--)
            {
                if (!_chunks[i].WriteAttempted) continue;
                try
                {
                    if (_chunkBackups[i].Restore(manager, in section))
                        _chunks[i].ReportRollbackLimit(diagnostics);
                }
                catch (Exception error) { firstFailure ??= error; }
            }
            for (int i = _sharedStarted - 1; i >= 0; i--)
            {
                var inverse = _shared[i].Undo;
                for (int j = 0; j < inverse.Count; j++)
                {
                    try { inverse[j].Write(manager, in section); }
                    catch (Exception error) { firstFailure ??= error; }
                }
            }
            if (firstFailure != null) ExceptionDispatchInfo.Capture(firstFailure).Throw();
        }
    }
}
