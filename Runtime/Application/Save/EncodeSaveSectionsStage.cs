using System;
using System.Collections.Generic;
using ECSave.Application.Execution;
using ECSave.Application.Pipeline;
using ECSave.Codec;
using ECSave.Codec.Format;
using ECSave.Codec.Store;
using ECSave.Dod.Jobs;
using ECSave.Dod.Store;
using ECSave.Registration;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using Unity.Jobs;
using Unity.Profiling;

namespace ECSave.Application.Save
{
    internal sealed class EncodeSaveSectionsStage : IStage<IndexedSaveSnapshot, EncodedSaveSections>
    {
        internal static readonly ProfilerMarker SectionLayoutWork = new ProfilerMarker("ECSave.Save.S6.SectionLayout");
        private readonly ushort _gameDataVersion;
        private readonly byte[] _worldIdentity;
        private readonly IReadOnlyList<IKernelScheduler> _schedulers;

        internal EncodeSaveSectionsStage(ushort gameDataVersion, byte[] worldIdentity,
            IReadOnlyList<IKernelScheduler> schedulers)
        {
            _gameDataVersion = gameDataVersion;
            _worldIdentity = worldIdentity ?? Array.Empty<byte>();
            _schedulers = schedulers;
        }

        public IStageRun<EncodedSaveSections> Start(in IndexedSaveSnapshot input, StageServices services) =>
            new Run(this, input, services);

        private sealed class Run : IStageRun<EncodedSaveSections>
        {
            private readonly EncodeSaveSectionsStage _stage;
            private readonly IndexedSaveSnapshot _input;
            private readonly StageServices _services;
            private NativeArray<int> _errorCounters;
            private NativeArray<ErrorRecord> _records;
            private ErrorWriter _errors;
            private EntityIdMap _ids;
            private NativeArray<byte>[] _canonicalSharedValues;
            private EncodeContext[] _contexts;
            private int[] _frameByType;
            private bool _outputScheduled;

            internal Run(EncodeSaveSectionsStage stage, IndexedSaveSnapshot input, StageServices services)
            {
                _stage = stage;
                _input = input;
                _services = services;
            }

            public JobHandle PendingJobs { get; private set; }
            public Action PendingWork => PrepareSections;
            public EncodedSaveSections Output { get; private set; }

            public unsafe StageWait Poll()
            {
                if (_outputScheduled)
                {
                    CheckErrors();
                    return StageWait.None;
                }

                var registry = _services.Registry;
                var buffers = _services.Buffers;
                if (registry.TypeCount != _input.Data.TypeCount || registry.TypeCount != _stage._schedulers.Count)
                    throw new PipelineFailureException(StoredErrorCode.SnapshotInconsistent);
                if (!_errorCounters.IsCreated)
                {
                    PrepareEncoding(in registry, buffers);
                    if (ScheduleSharedValues(in registry, buffers)) return StageWait.Jobs;
                }
                CheckErrors();
                if (_contexts == null)
                {
                    if (!_services.BaseSourceSave.IsEnabled) return StageWait.Offload;
                    PrepareSections();
                }
                return ScheduleEncoding();
            }

            private unsafe void PrepareSections()
            {
                using var timing = SectionLayoutWork.Auto();
                var registry = _services.Registry;
                var buffers = _services.Buffers;
                var frames = new List<SaveSectionRange>();
                var frameByType = new int[registry.TypeCount];
                var elementCounts = new int[registry.TypeCount];
                AddSection(frames, SectionKind.EntityTable, _input.EntityTablePayload.Length, out int payloadLength);
                PlanValueSections(in registry, TypeKind.Component, frames, frameByType, elementCounts, ref payloadLength);
                PlanValueSections(in registry, TypeKind.Buffer, frames, frameByType, elementCounts, ref payloadLength);
                using var sourceRowsByEntity = new NativeArray<int>(_input.Table.Exists.Length, Allocator.Persistent);
                var shared = PlanSharedSections(in registry, frames, frameByType, sourceRowsByEntity, buffers, ref payloadLength);
                PlanChunkSections(in registry, frames, frameByType, elementCounts, ref payloadLength);
                var singletonBindings = SaveSingletonBindings.Plan(in _input, in registry);
                SectionBytes baseSection = default;
                int baseSectionIndex = -1;
                if (_services.BaseSourceSave.IsEnabled)
                {
                    var input = new BaseSourceEncodeInput
                    {
                        Table = _input.Table, RequireInstanceScopedSubScenes = singletonBindings != null,
                    };
                    _services.BaseSourceSave.EncodeSection(in input, out baseSection);
                    if (baseSection.Bytes.IsCreated && baseSection.Bytes.Length > 0)
                    {
                        baseSectionIndex = frames.Count;
                        AddSection(frames, SectionKind.BaseSource, baseSection.Bytes.Length, out payloadLength);
                        var range = frames[baseSectionIndex];
                        range.InstanceScopedSubScenes = baseSection.Range.InstanceScopedSubScenes;
                        frames[baseSectionIndex] = range;
                    }
                }
                int firstFilter = frames.Count;
                for (int index = 0; index < registry.TypeCount; index++)
                {
                    var captured = _input.Data.Types[index];
                    if (captured.FilterMatchBitCount > 0)
                        AddSection(frames, SectionKind.FilterMatch, sizeof(ulong) + (long)captured.FilterMatchBitsLength, out payloadLength);
                }

                if (singletonBindings != null)
                    AddSection(frames, SectionKind.SingletonBindings, singletonBindings.PayloadLength, out payloadLength);

                var payload = buffers.AllocateArray<byte>(payloadLength, NativeArrayOptions.UninitializedMemory);
                NativeArray<byte>.Copy(_input.EntityTablePayload, 0, payload, 0, _input.EntityTablePayload.Length);
                if (baseSectionIndex >= 0)
                    NativeArray<byte>.Copy(baseSection.Bytes, 0, payload, frames[baseSectionIndex].Offset, baseSection.Bytes.Length);
                var sections = buffers.AllocateArray<SaveSectionRange>(frames.Count);
                for (int i = 0; i < frames.Count; i++) sections[i] = frames[i];
                var identity = buffers.AllocateArray<byte>(_stage._worldIdentity.Length);
                identity.CopyFrom(_stage._worldIdentity);
                byte* bytes = (byte*)payload.GetUnsafePtr();
                if (singletonBindings != null) singletonBindings.Write(bytes + frames[frames.Count - 1].Offset, in registry);

                var contexts = new EncodeContext[registry.TypeCount];
                for (int index = 0; index < registry.TypeCount; index++)
                {
                    int section = frameByType[index];
                    if (section == 0) continue;
                    var captured = _input.Data.Types[index];
                    var type = registry.Types[index];
                    int sectionOffset = frames[section].Offset;
                    if (type.Kind == TypeKind.SharedComponent)
                    {
                        shared[index].Write(bytes + sectionOffset, in type, _canonicalSharedValues[index]);
                        continue;
                    }
                    bool isBuffer = type.Kind == TypeKind.Buffer;
                    bool isChunk = type.Kind == TypeKind.ChunkComponent;
                    int rows = isChunk ? captured.ChunkGroupCount : captured.EntityCount;
                    var order = buffers.AllocateArray<int>(checked(rows * (isBuffer ? 2 : 1)), NativeArrayOptions.UninitializedMemory);
                    int valuesOffset = isChunk
                        ? WriteChunkMetadata(bytes + sectionOffset, in type, in captured, in _input, sourceRowsByEntity, order)
                        : WriteValueMetadata(bytes + sectionOffset, in type, in captured, elementCounts[index], _ids.References,
                            in _input, sourceRowsByEntity, order);
                    contexts[index] = new EncodeContext
                    {
                        Type = type, Source = _input.Data.Values,
                        SourceByteOffset = isBuffer ? captured.BufferElementByteOffset : captured.ValueByteOffset,
                        SourceRowCount = elementCounts[index], Destination = payload, DestinationByteOffset = sectionOffset + valuesOffset,
                        SourceRows = order, SourceRowsAreBufferSpans = isBuffer, EntityIds = _ids, Errors = _errors,
                    };
                }
                for (int index = 0; index < registry.TypeCount; index++)
                {
                    var captured = _input.Data.Types[index];
                    if (captured.FilterMatchBitCount == 0) continue;
                    int offset = frames[firstFilter++].Offset;
                    CanonicalFormat.WriteU64(bytes + offset, registry.Types[index].TypeKey);
                    byte* bits = (byte*)_input.Data.FilterMatchBits.GetUnsafeReadOnlyPtr();
                    UnsafeUtility.MemCpy(bytes + offset + sizeof(ulong), bits + captured.FilterMatchBitsOffset, captured.FilterMatchBitsLength);
                }

                _frameByType = frameByType;
                _contexts = contexts;
                Output = new EncodedSaveSections(_stage._gameDataVersion, identity, sections, payload);
            }

            private unsafe StageWait ScheduleEncoding()
            {
                JobHandle pending = default;
                try
                {
                    for (int index = 0; index < _contexts.Length; index++)
                    {
                        var context = _contexts[index];
                        if (context.SourceRowCount == 0) continue;
                        var args = new SectionArgs { TypeIndex = context.Type.TypeIndex, SectionIndex = _frameByType[index],
                            Count = context.SourceRowCount, Context = &context };
                        pending = _stage._schedulers[index].ScheduleEncode(in args, pending);
                    }
                }
                catch
                {
                    pending.Complete();
                    throw;
                }
                PendingJobs = pending;
                _outputScheduled = true;
                return StageWait.Jobs;
            }

            private unsafe void PrepareEncoding(in CompiledRegistryView registry, BufferScope buffers)
            {
                var descriptors = buffers.Own(new UnsafeHashMap<int, TypeDescriptor>(registry.TypeCount, Allocator.Persistent));
                foreach (var type in registry.Types)
                    if (!descriptors.TryAdd(type.TypeIndex, type)) throw new PipelineFailureException(StoredErrorCode.SnapshotInconsistent);
                var references = registry.Refs.IsCreated ? registry.Refs : buffers.AllocateArray<EntityRefDescriptor>(0).AsReadOnly();
                _ids = new EntityIdMap { Positions = _input.Table.Positions, DescriptorsByTypeIndex = descriptors.AsReadOnly(), References = references };
                _records = buffers.AllocateArray<ErrorRecord>(ErrorBuffer.Capacity, NativeArrayOptions.UninitializedMemory);
                _errorCounters = buffers.AllocateArray<int>(2);
                var counters = (int*)_errorCounters.GetUnsafePtr();
                var storage = buffers.AllocateArray<ErrorBuffer>(1);
                storage[0] = new ErrorBuffer { Records = (ErrorRecord*)_records.GetUnsafePtr(), Count = counters, DroppedCount = counters + 1 };
                _errors = new ErrorWriter((ErrorBuffer*)storage.GetUnsafePtr());
            }

            private void CheckErrors()
            {
                if (_errorCounters[0] != 0) throw new PipelineFailureException((StoredErrorCode)_records[0].Code);
            }

            private unsafe bool ScheduleSharedValues(in CompiledRegistryView registry, BufferScope buffers)
            {
                _canonicalSharedValues = new NativeArray<byte>[registry.TypeCount];
                var identity = buffers.AllocateArray<int>(0);
                JobHandle pending = default;
                bool scheduled = false;
                try
                {
                    for (int index = 0; index < registry.TypeCount; index++)
                    {
                        var type = registry.Types[index];
                        var captured = _input.Data.Types[index];
                        if (type.Kind != TypeKind.SharedComponent || captured.EntityCount == 0) continue;
                        int count = captured.SharedValueCount;
                        long length = (long)count * type.ElementSize;
                        if (count <= 0 || type.ElementSize < 0 || length > SaveFormatConstants.MaxUncompressedSize)
                            throw new PipelineFailureException(StoredErrorCode.SnapshotInconsistent);
                        var canonical = buffers.AllocateArray<byte>((int)length, NativeArrayOptions.UninitializedMemory);
                        _canonicalSharedValues[index] = canonical;
                        var context = new EncodeContext
                        {
                            Type = type, Source = _input.Data.Values, SourceByteOffset = captured.ValueByteOffset,
                            SourceRowCount = count, Destination = canonical, SourceRows = identity, EntityIds = _ids, Errors = _errors,
                        };
                        var args = new SectionArgs { TypeIndex = type.TypeIndex, SectionIndex = -1, Count = count, Context = &context };
                        pending = _stage._schedulers[index].ScheduleEncode(in args, pending);
                        scheduled = true;
                    }
                }
                catch
                {
                    pending.Complete();
                    throw;
                }
                PendingJobs = pending;
                return scheduled;
            }

            private SharedSectionOrder[] PlanSharedSections(in CompiledRegistryView registry, List<SaveSectionRange> frames,
                int[] frameByType, NativeArray<int> sourceRowsByEntity, BufferScope buffers, ref int payloadLength)
            {
                var shared = new SharedSectionOrder[registry.TypeCount];
                for (int index = 0; index < registry.TypeCount; index++)
                {
                    var type = registry.Types[index];
                    var captured = _input.Data.Types[index];
                    if (type.Kind != TypeKind.SharedComponent || captured.EntityCount == 0) continue;
                    var order = SharedSectionOrder.Build(in _input, in captured, type.ElementSize, sourceRowsByEntity,
                        _canonicalSharedValues[index], buffers);
                    shared[index] = order;
                    frameByType[index] = frames.Count;
                    var header = MakeHeader(in type, captured.EntityCount, order.ValueCount);
                    AddSection(frames, SectionKind.SharedComponent,
                        RequireLayout(SectionKind.SharedComponent, in header).Length, out payloadLength);
                }
                return shared;
            }

            private void PlanValueSections(in CompiledRegistryView registry, TypeKind kind, List<SaveSectionRange> frames,
                int[] frameByType, int[] elementCounts, ref int payloadLength)
            {
                bool isBuffer = kind == TypeKind.Buffer;
                for (int index = 0; index < registry.TypeCount; index++)
                {
                    var type = registry.Types[index];
                    var captured = _input.Data.Types[index];
                    if (type.Kind != kind || captured.EntityCount == 0) continue;
                    if (isBuffer && (type.RuntimeSize <= 0 || captured.BufferElementByteLength < 0 ||
                        captured.BufferElementByteLength % type.RuntimeSize != 0))
                        throw new PipelineFailureException(StoredErrorCode.SnapshotInconsistent);
                    int elementCount = isBuffer ? captured.BufferElementByteLength / type.RuntimeSize : captured.EntityCount;
                    var sectionKind = isBuffer ? SectionKind.Buffer : SectionKind.Component;
                    var header = MakeHeader(in type, captured.EntityCount, elementCount, captured.EnableBitsLength != 0);
                    frameByType[index] = frames.Count;
                    elementCounts[index] = elementCount;
                    AddSection(frames, sectionKind, RequireLayout(sectionKind, in header).Length, out payloadLength);
                }
            }

            private void PlanChunkSections(in CompiledRegistryView registry, List<SaveSectionRange> frames,
                int[] frameByType, int[] elementCounts, ref int payloadLength)
            {
                for (int index = 0; index < registry.TypeCount; index++)
                {
                    var type = registry.Types[index];
                    int groups = _input.Data.Types[index].ChunkGroupCount;
                    if (type.Kind != TypeKind.ChunkComponent || groups == 0) continue;
                    var header = MakeHeader(in type, groups, _input.Data.Types[index].ChunkEntityCount);
                    frameByType[index] = frames.Count;
                    elementCounts[index] = groups;
                    AddSection(frames, SectionKind.ChunkComponent,
                        RequireLayout(SectionKind.ChunkComponent, in header).Length, out payloadLength);
                }
            }
        }

        private static void AddSection(List<SaveSectionRange> sections, SectionKind kind, long length, out int totalPayloadLength)
        {
            var previous = sections.Count == 0 ? default : sections[sections.Count - 1];
            int offset = previous.Offset + previous.Length;
            long total = offset + length;
            if (length < 0 || total > SaveFormatConstants.MaxUncompressedSize || sections.Count == SaveFormatConstants.MaxSectionCount)
                throw new PipelineFailureException(StoredErrorCode.LimitExceeded);
            sections.Add(new SaveSectionRange { Kind = kind, Offset = offset, Length = (int)length });
            totalPayloadLength = (int)total;
        }

        private static unsafe int WriteValueMetadata(byte* output, in TypeDescriptor type, in TypeSnapshot captured, int elementCount,
            NativeArray<EntityRefDescriptor>.ReadOnly references, in IndexedSaveSnapshot indexed,
            NativeArray<int> sourceRowsByEntity, NativeArray<int> sourceOrder)
        {
            if (type.RefStart < 0 || type.RefStart > references.Length - type.RefCount)
                throw new PipelineFailureException(StoredErrorCode.SnapshotInconsistent);
            bool isBuffer = type.Kind == TypeKind.Buffer;
            var kind = isBuffer ? SectionKind.Buffer : SectionKind.Component;
            var header = MakeHeader(in type, captured.EntityCount, elementCount, captured.EnableBitsLength != 0);
            var layout = RequireLayout(kind, in header);
            TypeSectionFormat.WriteHeader(output, kind, in header);
            int cursor = layout.ReferenceOffsets;
            for (int index = 0; index < type.RefCount; index++, cursor += sizeof(uint))
                CanonicalFormat.WriteU32(output + cursor, (uint)references[type.RefStart + index].CanonicalOffset);

            cursor = layout.EntityIndices;
            int bitsOffset = layout.EnableBits;
            int elementCountsOffset = layout.ElementCounts;
            for (int i = 0; i < captured.EnableBitsLength; i++) output[bitsOffset + i] = 0;
            MapEntityRows(in indexed, in captured, sourceRowsByEntity);
            int destinationRow = 0;
            int writtenElements = 0;
            for (int index = 0; index < sourceRowsByEntity.Length; index++)
            {
                int sourceRow = sourceRowsByEntity[index];
                if (sourceRow < 0) continue;
                if (isBuffer)
                {
                    var range = indexed.Data.BufferRanges[captured.BufferRangeOffset + sourceRow];
                    if (range.x < 0 || range.y < 0 || range.x > elementCount - range.y ||
                        range.y > elementCount - writtenElements)
                        throw new PipelineFailureException(StoredErrorCode.SnapshotInconsistent);
                    sourceOrder[2 * destinationRow] = range.x;
                    sourceOrder[2 * destinationRow + 1] = range.y;
                    CanonicalFormat.WriteU32(output + elementCountsOffset + destinationRow * sizeof(uint), (uint)range.y);
                    writtenElements += range.y;
                }
                else sourceOrder[destinationRow] = sourceRow;
                CanonicalFormat.WriteU32(output + cursor, (uint)index);
                cursor += sizeof(uint);
                if (captured.EnableBitsLength != 0 &&
                    (indexed.Data.EnableBits[captured.EnableBitsOffset + (sourceRow >> 3)] & (1 << (sourceRow & 7))) != 0)
                    output[bitsOffset + (destinationRow >> 3)] |= (byte)(1 << (destinationRow & 7));
                destinationRow++;
            }
            if (isBuffer && writtenElements != elementCount) throw new PipelineFailureException(StoredErrorCode.SnapshotInconsistent);
            return layout.Values;
        }

        private static unsafe int WriteChunkMetadata(byte* output, in TypeDescriptor type, in TypeSnapshot captured,
            in IndexedSaveSnapshot indexed, NativeArray<int> sourceGroupsByFirstMember, NativeArray<int> sourceOrder)
        {
            int groups = captured.ChunkGroupCount;
            int memberCount = captured.ChunkEntityCount;
            using var members = new NativeArray<int>(memberCount, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            var memberIndices = members;
            var memberRanges = indexed.Data.ChunkGroupMemberRanges.GetSubArray(captured.ChunkGroupMemberRangeOffset, groups);
            using var seen = new NativeParallelHashSet<int>(memberCount, Allocator.Persistent);
            for (int index = 0; index < sourceGroupsByFirstMember.Length; index++) sourceGroupsByFirstMember[index] = -1;

            int nextMember = 0;
            for (int group = 0; group < groups; group++)
            {
                var range = memberRanges[group];
                if (range.x != nextMember || range.y <= 0 || range.y > memberCount - nextMember)
                    throw new PipelineFailureException(StoredErrorCode.SnapshotInconsistent);
                for (int member = 0; member < range.y; member++)
                {
                    var entity = indexed.Data.ChunkEntities[captured.ChunkEntityOffset + nextMember + member];
                    if (!indexed.Table.Positions.TryGetValue(entity, out int index) ||
                        (uint)index >= (uint)indexed.Table.Exists.Length || indexed.Table.Exists[index] == 0 || !seen.Add(index))
                        throw new PipelineFailureException(StoredErrorCode.SnapshotInconsistent);
                    memberIndices[nextMember + member] = index;
                }
                memberIndices.GetSubArray(nextMember, range.y).Sort();
                sourceGroupsByFirstMember[memberIndices[nextMember]] = group;
                nextMember += range.y;
            }
            if (nextMember != memberCount) throw new PipelineFailureException(StoredErrorCode.SnapshotInconsistent);

            var header = MakeHeader(in type, groups, memberCount);
            var layout = RequireLayout(SectionKind.ChunkComponent, in header);
            TypeSectionFormat.WriteHeader(output, SectionKind.ChunkComponent, in header);
            int countsOffset = layout.ElementCounts;
            int memberOffset = layout.EntityIndices;
            int destinationGroup = 0;
            for (int first = 0; first < sourceGroupsByFirstMember.Length; first++)
            {
                int group = sourceGroupsByFirstMember[first];
                if (group < 0) continue;
                sourceOrder[destinationGroup] = group;
                var range = memberRanges[group];
                CanonicalFormat.WriteU32(output + countsOffset + destinationGroup * sizeof(uint), (uint)range.y);
                for (int member = 0; member < range.y; member++, memberOffset += sizeof(uint))
                    CanonicalFormat.WriteU32(output + memberOffset, (uint)memberIndices[range.x + member]);
                destinationGroup++;
            }
            return layout.Values;
        }

        private static TypeSectionHeader MakeHeader(in TypeDescriptor type, int count, int groupedCount, bool hasEnableBits = false)
        {
            if ((uint)type.RefCount > ushort.MaxValue || type.ElementSize < 0 || count < 0 || groupedCount < 0)
                throw new PipelineFailureException(StoredErrorCode.SnapshotInconsistent);
            return new TypeSectionHeader
            {
                TypeKey = type.TypeKey, SchemaHash = type.SchemaHash, Flags = hasEnableBits ? TypeSectionFormat.EnableBitsFlag : (byte)0,
                ReferenceCount = (ushort)type.RefCount, Count = (uint)count,
                ElementSize = (uint)type.ElementSize, GroupedCount = (uint)groupedCount,
            };
        }

        private static TypeSectionLayout RequireLayout(SectionKind kind, in TypeSectionHeader header)
        {
            if (!TypeSectionFormat.TryGetLayout(kind, in header, out var layout))
                throw new PipelineFailureException(StoredErrorCode.LimitExceeded);
            return layout;
        }

        private static void MapEntityRows(in IndexedSaveSnapshot indexed, in TypeSnapshot captured, NativeArray<int> sourceRowsByEntity)
        {
            for (int index = 0; index < sourceRowsByEntity.Length; index++) sourceRowsByEntity[index] = -1;
            for (int row = 0; row < captured.EntityCount; row++)
            {
                var entity = indexed.Data.Entities[captured.EntityOffset + row];
                if (!indexed.Table.Positions.TryGetValue(entity, out int index) ||
                    (uint)index >= (uint)sourceRowsByEntity.Length || indexed.Table.Exists[index] == 0 ||
                    sourceRowsByEntity[index] != -1)
                    throw new PipelineFailureException(StoredErrorCode.SnapshotInconsistent);
                sourceRowsByEntity[index] = row;
            }
        }

        private struct SharedSectionOrder
        {
            private NativeArray<int> _entityIndices;
            private NativeArray<int> _valueIds;
            private NativeArray<int> _sourceValues;
            internal int ValueCount;

            internal static unsafe SharedSectionOrder Build(in IndexedSaveSnapshot indexed, in TypeSnapshot captured, int stride,
                NativeArray<int> sourceRowsByEntity, NativeArray<byte> canonicalValues, BufferScope buffers)
            {
                MapEntityRows(in indexed, in captured, sourceRowsByEntity);
                var result = new SharedSectionOrder
                {
                    _entityIndices = buffers.AllocateArray<int>(captured.EntityCount, NativeArrayOptions.UninitializedMemory),
                    _valueIds = buffers.AllocateArray<int>(captured.EntityCount, NativeArrayOptions.UninitializedMemory),
                    _sourceValues = buffers.AllocateArray<int>(captured.SharedValueCount, NativeArrayOptions.UninitializedMemory),
                };
                using var byHash = new NativeParallelMultiHashMap<ulong, int>(captured.SharedValueCount, Allocator.Persistent);
                using var knownStorage = new NativeArray<int>(captured.SharedValueCount, Allocator.Persistent);
                var knownIds = knownStorage;
                byte* values = (byte*)canonicalValues.GetUnsafeReadOnlyPtr();
                int row = 0;
                for (int index = 0; index < sourceRowsByEntity.Length; index++)
                {
                    int sourceRow = sourceRowsByEntity[index];
                    if (sourceRow < 0) continue;
                    int sourceValue = indexed.Data.SharedValueIds[captured.SharedValueIdOffset + sourceRow];
                    if ((uint)sourceValue >= (uint)captured.SharedValueCount)
                        throw new PipelineFailureException(StoredErrorCode.SnapshotInconsistent);
                    int known = knownIds[sourceValue];
                    if (known == 0)
                    {
                        known = result.GetOrAddValue(values, stride, sourceValue, byHash) + 1;
                        knownIds[sourceValue] = known;
                    }
                    result._entityIndices[row] = index;
                    result._valueIds[row++] = known - 1;
                }
                return result;
            }

            private unsafe int GetOrAddValue(byte* values, int stride, int sourceValue, NativeParallelMultiHashMap<ulong, int> byHash)
            {
                if (stride == 0)
                {
                    ValueCount = 1;
                    return 0;
                }
                byte* candidate = values + stride * sourceValue;
                ulong hash = new Xxh3Hasher().Hash(candidate, stride);
                foreach (int existing in byHash.GetValuesForKey(hash))
                    if (UnsafeUtility.MemCmp(candidate, values + stride * _sourceValues[existing], stride) == 0) return existing;
                int id = ValueCount++;
                _sourceValues[id] = sourceValue;
                byHash.Add(hash, id);
                return id;
            }

            internal unsafe void Write(byte* output, in TypeDescriptor type, NativeArray<byte> canonicalValues)
            {
                int count = _entityIndices.Length;
                var header = MakeHeader(in type, count, ValueCount);
                var layout = RequireLayout(SectionKind.SharedComponent, in header);
                TypeSectionFormat.WriteHeader(output, SectionKind.SharedComponent, in header);
                byte* entities = output + layout.EntityIndices;
                byte* ids = output + layout.ElementCounts;
                byte* values = output + layout.Values;
                for (int row = 0; row < count; row++)
                {
                    CanonicalFormat.WriteU32(entities + row * sizeof(uint), (uint)_entityIndices[row]);
                    CanonicalFormat.WriteU32(ids + row * sizeof(uint), (uint)_valueIds[row]);
                }
                if (type.ElementSize == 0) return;
                byte* source = (byte*)canonicalValues.GetUnsafeReadOnlyPtr();
                for (int value = 0; value < ValueCount; value++)
                    UnsafeUtility.MemCpy(values + value * type.ElementSize, source + _sourceValues[value] * type.ElementSize, type.ElementSize);
            }
        }
    }
}
