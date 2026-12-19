using ECSave.Registration;
using ECSave.Application.Execution;
using ECSave.Application.Pipeline;
using ECSave.Codec;
using ECSave.Codec.Store;
using ECSave.Dod.Store;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;

namespace ECSave
{
    internal static class DeltaValueEncoder
    {
        internal static unsafe NativeArray<byte>.ReadOnly Encode(IKernelScheduler scheduler, BufferScope destinationBuffers,
            in TypeDescriptor type, in RecordedBaseValue row,
            NativeArray<byte>.ReadOnly snapshot, in EntityIdMap ids, BufferScope scratch)
        {
            var destination = destinationBuffers.AllocateArray<byte>(checked(row.ElementCount * type.ElementSize));
            if (destination.Length == 0) return destination.AsReadOnly();
            var source = scratch.AllocateArray<byte>(row.Length);
            NativeArray<byte>.Copy(snapshot, row.Offset, source, 0, row.Length);
            var records = scratch.AllocateArray<ErrorRecord>(ErrorBuffer.Capacity);
            int count = 0, dropped = 0;
            var errors = new ErrorBuffer { Count = &count, DroppedCount = &dropped, Records = (ErrorRecord*)records.GetUnsafePtr() };
            var context = new EncodeContext { Type = type, Source = source, SourceRowCount = row.ElementCount,
                SourceRows = scratch.AllocateArray<int>(0), Destination = destination, EntityIds = ids, Errors = new ErrorWriter(&errors) };
            var args = new SectionArgs { TypeIndex = type.TypeIndex, Count = row.ElementCount, Context = &context };
            scheduler.ScheduleEncode(in args, default).Complete();
            if (errors.WrittenCount != 0 || errors.Dropped != 0) throw new PipelineFailureException(StoredErrorCode.CompatibilityFailed);
            return destination.AsReadOnly();
        }
    }
}
