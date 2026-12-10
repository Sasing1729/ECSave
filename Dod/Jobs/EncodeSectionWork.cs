using System;
using ECSave.Codec;
using ECSave.Dod.Store;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;

namespace ECSave.Dod.Jobs
{
    /// <summary>Encodes the value region of one section in the order computed by S6.</summary>
    internal unsafe struct EncodeSectionWork
    {
        [ReadOnly] private NativeArray<byte> _source;
        [ReadOnly] private NativeArray<int> _sourceRows;
        [WriteOnly] private NativeArray<byte> _destination;
        private EntityIdMap _entityIds;
        private ErrorWriter _errors;
        private int _typeIndex, _sectionIndex, _count;
        private int _sourceOffset, _sourceRowCount, _runtimeStride;
        private int _destinationOffset, _canonicalStride;
        private bool _sourceRowsAreBufferSpans;

        public static bool TryPrepare(in SectionWorkArguments args, out EncodeSectionWork work)
        {
            work = default;
            if (args.Context == null)
                throw new ArgumentException("An EncodeContext is required.", nameof(args));

            ref readonly var context = ref *(EncodeContext*)args.Context;
            var type = context.Type;
            if (type.TypeIndex != args.TypeIndex || args.Count < 0 || type.RuntimeSize < 0 ||
                type.ElementSize < 0 || context.SourceRowCount < 0)
                throw new ArgumentException("The encode context does not describe this section.", nameof(args));

            if (args.Count == 0 || type.ElementSize == 0) return false;

            if (type.RuntimeSize == 0 || !context.Source.IsCreated || !context.Destination.IsCreated ||
                !context.SourceRows.IsCreated ||
                !Fits(context.SourceByteOffset, context.SourceRowCount, type.RuntimeSize, context.Source.Length) ||
                !Fits(context.DestinationByteOffset, args.Count, type.ElementSize, context.Destination.Length) ||
                !HasValidSourceOrder(in context, args.Count))
                throw new ArgumentException("The encode context contains an invalid value range.", nameof(args));

            work = new EncodeSectionWork
            {
                _source = context.Source,
                _sourceRows = context.SourceRows,
                _destination = context.Destination,
                _entityIds = context.EntityIds,
                _errors = context.Errors,
                _typeIndex = args.TypeIndex,
                _sectionIndex = args.SectionIndex,
                _count = args.Count,
                _sourceOffset = context.SourceByteOffset,
                _sourceRowCount = context.SourceRowCount,
                _runtimeStride = type.RuntimeSize,
                _destinationOffset = context.DestinationByteOffset,
                _canonicalStride = type.ElementSize,
                _sourceRowsAreBufferSpans = context.SourceRowsAreBufferSpans,
            };
            return true;
        }

        public void Execute<TKernel>() where TKernel : struct, ISectionKernel
        {
            byte* source = (byte*)NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(_source) + _sourceOffset;
            byte* destination = (byte*)NativeArrayUnsafeUtility.GetUnsafePtr(_destination) + _destinationOffset;
            var kernel = default(TKernel);
            var args = new KernelEncodeArgs
            {
                TypeIndex = _typeIndex,
                Ids = _entityIds,
                Source = source,
                Destination = destination,
                Count = _count,
            };

            if (_sourceRowsAreBufferSpans)
            {
                EncodeBufferSpans(ref kernel, ref args, source, destination);
                return;
            }
            if (_sourceRows.Length == 0)
            {
                kernel.Encode(in args, ref _errors);
                return;
            }

            args.Count = 1;
            for (int row = 0; row < _count; row++)
            {
                int sourceRow = _sourceRows[row];
                if ((uint)sourceRow >= (uint)_sourceRowCount)
                {
                    _errors.Push(StoredErrorCode.SnapshotInconsistent, _typeIndex, _sectionIndex,
                        itemIndex: row, detail: sourceRow);
                    return;
                }

                args.Source = source + (long)sourceRow * _runtimeStride;
                args.Destination = destination + (long)row * _canonicalStride;
                args.RowOffset = row;
                kernel.Encode(in args, ref _errors);
            }
        }

        private void EncodeBufferSpans<TKernel>(ref TKernel kernel, ref KernelEncodeArgs args, byte* source, byte* destination)
            where TKernel : struct, ISectionKernel
        {
            int written = 0;
            for (int index = 0; index < _sourceRows.Length; index += 2)
            {
                int start = _sourceRows[index];
                int length = _sourceRows[index + 1];
                if (start < 0 || length < 0 || start > _sourceRowCount - length || length > _count - written)
                {
                    _errors.Push(StoredErrorCode.SnapshotInconsistent, _typeIndex, _sectionIndex, itemIndex: written);
                    return;
                }
                if (length == 0) continue;

                args.Source = source + (long)start * _runtimeStride;
                args.Destination = destination + (long)written * _canonicalStride;
                args.Count = length;
                args.RowOffset = written;
                kernel.Encode(in args, ref _errors);
                written += length;
            }
            if (written != _count)
                _errors.Push(StoredErrorCode.SnapshotInconsistent, _typeIndex, _sectionIndex, itemIndex: written);
        }

        private static bool HasValidSourceOrder(in EncodeContext context, int outputCount)
        {
            if (context.SourceRowsAreBufferSpans)
                return context.Type.Kind == TypeKind.Buffer && context.SourceRows.Length != 0 &&
                    (context.SourceRows.Length & 1) == 0 && outputCount <= context.SourceRowCount;
            return context.SourceRows.Length == 0
                ? outputCount <= context.SourceRowCount
                : outputCount == context.SourceRows.Length;
        }

        private static bool Fits(int offset, int count, int stride, int length) =>
            offset >= 0 && offset + (long)count * stride <= length;
    }
}
