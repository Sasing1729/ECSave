using System;
using System.Collections.Generic;
using ECSave.Application.Execution;
using ECSave.Codec;
using ECSave.Codec.Store;
using ECSave.Dod.Store;
using ECSave.Registration;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;

namespace ECSave.Application.BaseSource
{
    internal static unsafe class BaseStateCanonicalHasher
    {
        internal static Bytes16? Compute(int section, in RecordedBaseState snapshot, in CompiledRegistryView registry,
            IReadOnlyList<IKernelScheduler> schedulers, Func<Entity, BaseStateReference> identifyReference)
        {
            using var buffers = new BufferScope();
            var keys = buffers.AllocateArray<ulong>(snapshot.Members.Length);
            for (int index = 0; index < keys.Length; index++) keys[index] = snapshot.Members[index].Key;
            var rows = buffers.AllocateArray<BaseStateHashRow>(snapshot.Values.Length);
            long valueLength = 0;
            foreach (var row in snapshot.Values)
            {
                if (!registry.TryFindByTypeKey(row.TypeKey, out int index) || row.ElementCount < 0) return null;
                valueLength += (long)registry.Types[index].ElementSize * row.ElementCount;
                if (valueLength > SaveFormatConstants.MaxUncompressedSize) return null;
            }
            var values = buffers.AllocateArray<byte>((int)valueLength, NativeArrayOptions.UninitializedMemory);
            var references = buffers.AllocateList<BaseStateReference>();
            var runtime = buffers.AllocateArray<byte>(snapshot.Bytes.Length);
            NativeArray<byte>.Copy(snapshot.Bytes, runtime);
            var descriptorMap = buffers.Own(new UnsafeHashMap<int, TypeDescriptor>(registry.TypeCount, Allocator.Persistent));
            foreach (var type in registry.Types) descriptorMap.Add(type.TypeIndex, type);
            var positions = buffers.Own(new UnsafeHashMap<Entity, int>(1, Allocator.Persistent));
            var ids = new EntityIdMap
            {
                DescriptorsByTypeIndex = descriptorMap.AsReadOnly(),
                Positions = positions.AsReadOnly(),
                References = registry.Refs.IsCreated ? registry.Refs : buffers.AllocateArray<EntityRefDescriptor>(0).AsReadOnly(),
            };
            var errorRows = buffers.AllocateArray<ErrorRecord>(ErrorBuffer.Capacity);
            var counters = buffers.AllocateArray<int>(2);
            var count = (int*)counters.GetUnsafePtr();
            var errors = new ErrorBuffer { Records = (ErrorRecord*)errorRows.GetUnsafePtr(), Count = count, DroppedCount = count + 1 };
            var input = (byte*)runtime.GetUnsafeReadOnlyPtr();
            var contiguousOrder = buffers.AllocateArray<int>(0);
            int offset = 0;
            for (int rowIndex = 0; rowIndex < rows.Length; rowIndex++)
            {
                var row = snapshot.Values[rowIndex];
                if (!registry.TryFindByTypeKey(row.TypeKey, out int typeIndex)) return null;
                var type = registry.Types[typeIndex];
                if ((uint)typeIndex >= (uint)schedulers.Count || row.Offset < 0 ||
                    (long)row.ElementCount * type.RuntimeSize != row.Length || row.Offset > runtime.Length - row.Length)
                    return null;
                int start = references.Length;
                for (int element = 0; element < row.ElementCount; element++)
                    for (int ordinal = 0; ordinal < type.RefCount; ordinal++)
                    {
                        var reference = ids.References[type.RefStart + ordinal];
                        if (!reference.Declared) continue;
                        Entity target = default;
                        UnsafeUtility.MemCpy(&target, input + row.Offset + element * type.RuntimeSize + reference.RuntimeOffset, sizeof(Entity));
                        var resolved = target == Entity.Null
                            ? new BaseStateReference { Kind = BaseStateReferenceKind.Null }
                            : identifyReference(target);
                        if (resolved.Kind == BaseStateReferenceKind.Unresolved) return null;
                        resolved.Offset = element * type.ElementSize + reference.CanonicalOffset;
                        references.Add(resolved);
                    }
                int length = row.ElementCount * type.ElementSize;
                rows[rowIndex] = new BaseStateHashRow
                {
                    EntityKey = row.EntityKey, TypeKey = row.TypeKey, SchemaHash = type.SchemaHash,
                    Kind = type.Kind, ElementCount = (uint)row.ElementCount, EnableState = row.EnableState,
                    ValueStart = offset, ValueLength = length, ReferenceStart = start, ReferenceCount = references.Length - start,
                };
                if (length > 0)
                {
                    var context = new EncodeContext
                    {
                        Type = type, Source = runtime, SourceByteOffset = row.Offset, SourceRowCount = row.ElementCount,
                        Destination = values, DestinationByteOffset = offset, SourceRows = contiguousOrder,
                        EntityIds = ids, Errors = new ErrorWriter(&errors),
                    };
                    var args = new SectionArgs { TypeIndex = type.TypeIndex, Count = row.ElementCount, Context = &context };
                    schedulers[typeIndex].ScheduleEncode(in args, default).Complete();
                    if (errors.WrittenCount != 0 || errors.Dropped != 0) return null;
                }
                offset += length;
            }
            return BaseStateContentHash.TryHashSection(section, keys, rows, values, references.AsArray().AsReadOnly(), out var hash)
                ? hash : null;
        }
    }
}
