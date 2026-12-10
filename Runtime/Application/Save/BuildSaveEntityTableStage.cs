using System;
using System.Collections.Generic;
using ECSave.Application.Execution;
using ECSave.Application.Pipeline;
using ECSave.Codec.Format;
using ECSave.Dod.Jobs;
using ECSave.Dod.Store;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using Unity.Jobs;
using Unity.Profiling;

namespace ECSave.Application.Save
{
    internal readonly struct IndexedSaveSnapshot
    {
        internal readonly SnapshotData Data;
        internal readonly EntityTable Table;
        internal readonly NativeArray<byte> EntityTablePayload;
        internal readonly NativeArray<PiStateRecord>.ReadOnly AutoTombstones;
        internal readonly int LivePiCount;
        internal readonly int EntityOrderVersion;

        internal IndexedSaveSnapshot(SnapshotData data, EntityTable table, NativeArray<byte> entityTablePayload,
            NativeArray<PiStateRecord>.ReadOnly autoTombstones, int livePiCount, int entityOrderVersion)
        {
            Data = data;
            Table = table;
            EntityTablePayload = entityTablePayload;
            AutoTombstones = autoTombstones;
            LivePiCount = livePiCount;
            EntityOrderVersion = entityOrderVersion;
        }
    }

    internal sealed class BuildSaveEntityTableStage : IStage<CapturedSaveSnapshot, IndexedSaveSnapshot>
    {
        internal static readonly ProfilerMarker BuildWork = new ProfilerMarker("ECSave.Save.S5.EntityTable");
        internal static readonly ProfilerMarker PollWork = new ProfilerMarker("ECSave.Save.S5.Poll");
        public IStageRun<IndexedSaveSnapshot> Start(in CapturedSaveSnapshot input, StageServices services) =>
            new Run(input, services.Buffers);

        private sealed class Run : IStageRun<IndexedSaveSnapshot>
        {
            private readonly CapturedSaveSnapshot _snapshot;
            private readonly BufferScope _buffers;

            internal Run(CapturedSaveSnapshot snapshot, BufferScope buffers)
            {
                _snapshot = snapshot;
                _buffers = buffers;
                PendingWork = BuildTable;
            }

            private EntityTable _table;
            private SnapshotData _data;
            private NativeArray<byte> _payload;
            private NativeArray<int> _bitCounts;
            private NativeArray<PiStateRecord>.ReadOnly _autoTombstones;
            private int _livePiCount;

            public JobHandle PendingJobs { get; private set; }
            public Action PendingWork { get; }
            public IndexedSaveSnapshot Output { get; private set; }

            public StageWait Poll()
            {
                using var timing = PollWork.Auto();
                if (Output.EntityTablePayload.IsCreated) return StageWait.None;
                if (!_table.Exists.IsCreated) return StageWait.Offload;
                if (!_payload.IsCreated)
                {
                    Schedule();
                    return StageWait.Jobs;
                }

                for (int index = 0; index < _data.TypeCount; index++)
                {
                    int bitCount = _bitCounts[index];
                    if (bitCount < 0) throw new PipelineFailureException(StoredErrorCode.SnapshotInconsistent);
                    var type = _data.Types[index];
                    type.FilterMatchBitCount = bitCount;
                    if (bitCount == 0)
                    {
                        type.FilterMatchBitsOffset = 0;
                        type.FilterMatchBitsLength = 0;
                    }
                    type.FilterMatchEntityOffset = 0;
                    type.FilterMatchEntityCount = 0;
                    _data.Types[index] = type;
                }
                _snapshot.FilterMatchScratch.Dispose();
                _data.FilterMatchEntities = default;
                Output = new IndexedSaveSnapshot(_data, _table, _payload, _autoTombstones, _livePiCount, _snapshot.EntityOrderVersion);
                return StageWait.None;
            }

            private void BuildTable()
            {
                var autoTombstones = _buffers.AllocateList<PiStateRecord>();
                _table = Build(in _snapshot, _buffers, autoTombstones, out _livePiCount);
                _autoTombstones = autoTombstones.AsArray().AsReadOnly();
            }

            private void Schedule()
            {
                _data = _snapshot.Data;
                int bytesPerType = (int)((_table.Exists.Length + 7L) / 8);
                long bitBytes = 0;
                for (int index = 0; index < _data.TypeCount; index++)
                    if (_data.Types[index].FilterMatchEntityCount != 0)
                        bitBytes += bytesPerType;
                if (bitBytes > int.MaxValue) throw new PipelineFailureException(StoredErrorCode.LimitExceeded);

                _data.FilterMatchBits = _buffers.AllocateArray<byte>((int)bitBytes, NativeArrayOptions.UninitializedMemory);
                _bitCounts = _buffers.AllocateArray<int>(_data.TypeCount);
                int payloadLength = (int)EntityTableFormat.PayloadLength((uint)_table.Exists.Length, (uint)_table.PiCount);
                _payload = _buffers.AllocateArray<byte>(payloadLength, NativeArrayOptions.UninitializedMemory);
                JobHandle pending = new EncodeEntityTableJob { Table = _table, Payload = _payload }.Schedule();
                try
                {
                    int offset = 0;
                    for (int index = 0; index < _data.TypeCount; index++)
                    {
                        var type = _data.Types[index];
                        if (type.FilterMatchEntityCount == 0 || bytesPerType == 0) continue;
                        type.FilterMatchBitsOffset = offset;
                        type.FilterMatchBitsLength = bytesPerType;
                        _data.Types[index] = type;
                        pending = new FilterMatchJob
                        {
                            MatchEntities = _data.FilterMatchEntities,
                            Exists = _table.Exists,
                            Bits = _data.FilterMatchBits,
                            Positions = _table.Positions,
                            EntityOffset = type.FilterMatchEntityOffset,
                            MatchEntityCount = type.FilterMatchEntityCount,
                            BitsOffset = offset,
                            BitsLength = bytesPerType,
                            TypeIndex = type.TypeIndex,
                            BitCount = _bitCounts.GetSubArray(index, 1),
                        }.Schedule(pending);
                        offset += bytesPerType;
                    }
                }
                catch
                {
                    pending.Complete();
                    throw;
                }
                PendingJobs = pending;
            }
        }

        private static EntityTable Build(in CapturedSaveSnapshot snapshot, BufferScope buffers,
            NativeList<PiStateRecord> autoTombstones, out int livePiCount)
        {
            using var timing = BuildWork.Auto();
            int piCount = snapshot.PiStates.Length;
            using var piStorage = new NativeArray<PiStateRecord>(piCount, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            var sortedPi = piStorage;
            for (int i = 0; i < piCount; i++) sortedPi[i] = snapshot.PiStates[i];
            sortedPi.Sort(new ByPersistentId());

            var positions = new UnsafeHashMap<Entity, int>(piCount, Allocator.Persistent);
            try
            {
                var table = BuildRows(in snapshot, sortedPi, ref positions, buffers, autoTombstones, out livePiCount);
                buffers.Own(positions);
                return table;
            }
            catch
            {
                positions.Dispose();
                throw;
            }
        }

        private static EntityTable BuildRows(in CapturedSaveSnapshot snapshot, NativeArray<PiStateRecord> sortedPi,
            ref UnsafeHashMap<Entity, int> positions, BufferScope buffers, NativeList<PiStateRecord> autoTombstones, out int livePiCount)
        {
            int piCount = sortedPi.Length;
            for (int i = 0; i < piCount; i++)
            {
                var record = sortedPi[i];
                if (i > 0 && sortedPi[i - 1].Id == record.Id)
                    throw new PipelineFailureException(StoredErrorCode.PiDuplicate);
                if (record.Entity != Entity.Null && !positions.TryAdd(record.Entity, i))
                    throw new PipelineFailureException(StoredErrorCode.SnapshotInconsistent);
            }

            using var logicalStorage = new NativeList<Entity>(Allocator.Persistent);
            var logical = logicalStorage;
            foreach (var entity in snapshot.Data.Entities) AddLogicalEntity(entity, ref positions, logical, sortedPi);
            if (snapshot.Data.ChunkEntities.IsCreated)
                foreach (var entity in snapshot.Data.ChunkEntities) AddLogicalEntity(entity, ref positions, logical, sortedPi);
            foreach (var entity in snapshot.SelectedEntities) AddLogicalEntity(entity, ref positions, logical, sortedPi);
            var sortedLogical = logical.AsArray();
            sortedLogical.Sort(new ByEntityIndexAndVersion());
            long count = (long)piCount + sortedLogical.Length;
            if (count > int.MaxValue ||
                EntityTableFormat.PayloadLength((uint)count, (uint)piCount) > SaveFormatConstants.MaxUncompressedSize)
                throw new PipelineFailureException(StoredErrorCode.LimitExceeded);

            var table = AllocateTable((int)count, piCount, buffers);
            livePiCount = 0;
            for (int i = 0; i < piCount; i++)
            {
                var record = sortedPi[i];
                var id = record.Id;
                table.Kind[i] = (byte)id.Kind;
                table.IdentityType[i] = id.IdentityType;
                table.Low[i] = id.Low;
                table.High[i] = id.High;
                table.StateMarker[i] = id.Kind == StoredPersistentIdKind.Derived ? (byte)1 : (byte)0;
                table.Exists[i] = record.Exists ? (byte)1 : (byte)0;
                table.Source[i] = record.Exists ? record.Entity : Entity.Null;
                if (record.Exists) livePiCount++;
            }
            foreach (var record in snapshot.PiStates)
                if (!record.Exists && record.Id.Kind == StoredPersistentIdKind.AutoAssigned) autoTombstones.Add(record);
            for (int i = 0; i < sortedLogical.Length; i++)
            {
                int index = piCount + i;
                var entity = sortedLogical[i];
                table.LogicalEntityId[index] = (uint)i;
                table.Exists[index] = 1;
                table.Source[index] = entity;
                positions[entity] = index;
            }
            table.Positions = positions.AsReadOnly();
            return table;
        }

        private static void AddLogicalEntity(Entity entity, ref UnsafeHashMap<Entity, int> positions,
            NativeList<Entity> logical, NativeArray<PiStateRecord> sortedPi)
        {
            if (entity == Entity.Null) throw new PipelineFailureException(StoredErrorCode.SnapshotInconsistent);
            if (positions.TryGetValue(entity, out int index))
            {
                if (index >= 0 && !sortedPi[index].Exists)
                    throw new PipelineFailureException(StoredErrorCode.SnapshotInconsistent);
                return;
            }
            positions.Add(entity, -1);
            logical.Add(entity);
        }

        private static EntityTable AllocateTable(int count, int piCount, BufferScope buffers) => new EntityTable
        {
            Kind = buffers.AllocateArray<byte>(count),
            IdentityType = buffers.AllocateArray<ulong>(count),
            Low = buffers.AllocateArray<ulong>(count),
            High = buffers.AllocateArray<ulong>(count),
            LogicalEntityId = buffers.AllocateArray<uint>(count),
            Exists = buffers.AllocateArray<byte>(count),
            StateMarker = buffers.AllocateArray<byte>(count),
            Source = buffers.AllocateArray<Entity>(count),
            PiCount = piCount,
        };

        private struct ByPersistentId : IComparer<PiStateRecord>
        {
            public int Compare(PiStateRecord first, PiStateRecord second) => first.Id.CompareTo(second.Id);
        }

        private struct ByEntityIndexAndVersion : IComparer<Entity>
        {
            public int Compare(Entity first, Entity second)
            {
                int index = first.Index.CompareTo(second.Index);
                return index != 0 ? index : first.Version.CompareTo(second.Version);
            }
        }
    }
}
