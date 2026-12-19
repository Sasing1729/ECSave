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

namespace ECSave.Application.Save
{
    internal static class SaveSectionLayout
    {
        internal static void AddSection(List<SaveSectionRange> sections, SectionKind kind, long length, out int totalPayloadLength)
        {
            var previous = sections.Count == 0 ? default : sections[sections.Count - 1];
            int offset = previous.Offset + previous.Length;
            long total = offset + length;
            if (length < 0 || total > SaveFormatConstants.MaxUncompressedSize || sections.Count == SaveFormatConstants.MaxSectionCount)
                throw new PipelineFailureException(StoredErrorCode.LimitExceeded);
            sections.Add(new SaveSectionRange { Kind = kind, Offset = offset, Length = (int)length });
            totalPayloadLength = (int)total;
        }

        internal static TypeSectionHeader MakeHeader(in TypeDescriptor type, int count, int groupedCount, bool hasEnableBits = false)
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

        internal static TypeSectionLayout RequireLayout(SectionKind kind, in TypeSectionHeader header)
        {
            if (!TypeSectionFormat.TryGetLayout(kind, in header, out var layout))
                throw new PipelineFailureException(StoredErrorCode.LimitExceeded);
            return layout;
        }
    }
}
