using ECSave;
using ECSave.Codec.Format;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;

namespace ECSave.Dod.Validation
{
    internal static unsafe class SaveSectionReader
    {
        internal static bool ReadSections(byte* data, int length, in HeaderInfo header,
            NativeArray<SectionEntry> sectionIndex, out ValidationBounds bounds, out StoredErrorCode error)
        {
            bounds = default;
            error = default;
            if (data == null || length < 0 || length > SaveFormatConstants.MaxUncompressedSize || header.SectionCount == 0 ||
                !sectionIndex.IsCreated || sectionIndex.Length != header.SectionCount ||
                header.SectionsOffset < SaveFormatConstants.HeaderFixedSize || header.SectionsOffset > length)
            {
                error = StoredErrorCode.BoundsExceeded;
                return false;
            }

            int cursor = header.SectionsOffset;
            ushort previousKind = 0;
            ulong previousTypeKey = 0;
            bool sawEntityTable = false;
            bool sawBaseSource = false;
            for (int i = 0; i < header.SectionCount; i++)
            {
                if (cursor > length - SaveFormatConstants.SectionFrameSize)
                {
                    error = StoredErrorCode.BoundsExceeded;
                    return false;
                }

                SaveDataFrameFormat.ReadSectionFrame(data + cursor, out ushort kind, out uint payloadLength);
                long payloadStart = (long)cursor + SaveFormatConstants.SectionFrameSize;
                long payloadEnd = payloadStart + payloadLength;
                if (kind < (ushort)SectionKind.EntityTable || kind > (ushort)SectionKind.RestoreRequirements ||
                    payloadEnd > length || payloadEnd > int.MaxValue || kind < previousKind)
                {
                    error = kind < (ushort)SectionKind.EntityTable || kind > (ushort)SectionKind.RestoreRequirements
                        ? StoredErrorCode.SectionMalformed : StoredErrorCode.BoundsExceeded;
                    return false;
                }

                var entry = new SectionEntry
                {
                    Kind = kind,
                    FrameOffset = cursor,
                    PayloadOffset = (int)payloadStart,
                    Length = (int)payloadLength,
                    RefOffsetsOffset = -1,
                    EntityIndicesOffset = -1,
                    EnableBitsOffset = -1,
                    ElementCountsOffset = -1,
                    ValuesOffset = -1,
                };

                if (kind == (ushort)SectionKind.EntityTable)
                {
                    if (i != 0 || sawEntityTable || payloadLength < EntityTableFormat.HeaderSize)
                    {
                        error = StoredErrorCode.SectionMalformed;
                        return false;
                    }
                    sawEntityTable = true;
                    EntityTableFormat.ReadHeader(data + payloadStart, out uint entityCount, out uint piCount);
                    if (entityCount > int.MaxValue || piCount > entityCount)
                    {
                        error = StoredErrorCode.LimitExceeded;
                        return false;
                    }
                    long expectedLength = EntityTableFormat.PayloadLength(entityCount, piCount);
                    if (expectedLength != payloadLength)
                    {
                        error = StoredErrorCode.SectionMalformed;
                        return false;
                    }
                    bounds.EntityCount = (int)entityCount;
                    bounds.PiCount = (int)piCount;
                    entry.Count = entityCount;
                }
                else if (kind >= (ushort)SectionKind.Component && kind <= (ushort)SectionKind.ChunkComponent)
                {
                    if (!TryReadTypeSection(data, kind, (int)payloadStart, (int)payloadLength,
                        bounds.EntityCount, ref entry, out error))
                    {
                        return false;
                    }
                    if (entry.TypeKey == 0 || (kind == previousKind && entry.TypeKey <= previousTypeKey))
                    {
                        error = StoredErrorCode.SectionMalformed;
                        return false;
                    }
                    previousTypeKey = entry.TypeKey;
                }
                else if (kind == (ushort)SectionKind.BaseSource)
                {
                    if (sawBaseSource || !TryReadBaseSource(data, (int)payloadStart, (int)payloadLength, header.FormatVersion, ref entry))
                    {
                        error = StoredErrorCode.SectionMalformed;
                        return false;
                    }
                    sawBaseSource = true;
                }
                else if (kind == previousKind && kind == (ushort)SectionKind.FilterMatch)
                {
                    if (payloadLength < 8)
                    {
                        error = StoredErrorCode.SectionMalformed;
                        return false;
                    }
                    entry.TypeKey = CanonicalFormat.ReadU64(data + payloadStart);
                    if (entry.TypeKey == 0 || entry.TypeKey <= previousTypeKey)
                    {
                        error = StoredErrorCode.SectionMalformed;
                        return false;
                    }
                    previousTypeKey = entry.TypeKey;
                }
                else if (kind == (ushort)SectionKind.FilterMatch)
                {
                    if (payloadLength < 8)
                    {
                        error = StoredErrorCode.SectionMalformed;
                        return false;
                    }
                    entry.TypeKey = CanonicalFormat.ReadU64(data + payloadStart);
                    if (entry.TypeKey == 0)
                    {
                        error = StoredErrorCode.SectionMalformed;
                        return false;
                    }
                    previousTypeKey = entry.TypeKey;
                }

                else if (kind == (ushort)SectionKind.SingletonBindings)
                {
                    if (header.FormatVersion < SaveFormatConstants.ExistingSingletonFormatVersion || kind == previousKind ||
                        !SingletonBindingsFormat.TryReadHeader(data + payloadStart, entry.Length, out entry.Count))
                    {
                        error = StoredErrorCode.SectionMalformed;
                        return false;
                    }
                }

                else if (kind == (ushort)SectionKind.RestoreRequirements)
                {
                    if (header.FormatVersion != SaveFormatConstants.FullRestoreFormatVersion || kind == previousKind ||
                        entry.Length != 1 || data[payloadStart] != SaveFormatConstants.RequireFullRestore)
                    {
                        error = StoredErrorCode.SectionMalformed;
                        return false;
                    }
                }

                sectionIndex[i] = entry;
                previousKind = kind;
                cursor = (int)payloadEnd;
            }

            if (!sawEntityTable || cursor != length ||
                ((header.FormatVersion is SaveFormatConstants.SectionScopedBaseSourceVersion or
                    SaveFormatConstants.InstanceScopedBaseSourceVersion) && !sawBaseSource) ||
                (header.FormatVersion == SaveFormatConstants.ExistingSingletonFormatVersion &&
                    previousKind != (ushort)SectionKind.SingletonBindings) ||
                (header.FormatVersion == SaveFormatConstants.FullRestoreFormatVersion &&
                    previousKind != (ushort)SectionKind.RestoreRequirements))
            {
                error = StoredErrorCode.SectionMalformed;
                return false;
            }

            SortByTypeKey(sectionIndex);
            int groupStart = 0;
            while (groupStart < sectionIndex.Length)
            {
                ulong key = sectionIndex[groupStart].TypeKey;
                int typeSectionCount = 0;
                int groupEnd = groupStart;
                while (groupEnd < sectionIndex.Length && sectionIndex[groupEnd].TypeKey == key)
                {
                    if (key != 0 && IsTypeSection(sectionIndex[groupEnd].Kind)) typeSectionCount++;
                    groupEnd++;
                }
                if (typeSectionCount > 1)
                {
                    error = StoredErrorCode.SectionMalformed;
                    return false;
                }
                groupStart = groupEnd;
            }
            return true;
        }

        private static bool TryReadTypeSection(byte* data, ushort kind, int payloadOffset, int length,
            int entityCount, ref SectionEntry entry, out StoredErrorCode error)
        {
            error = StoredErrorCode.SectionMalformed;
            var sectionKind = (SectionKind)kind;
            if (!TypeSectionFormat.TryReadHeader(data + payloadOffset, length, sectionKind, out var header) ||
                header.TypeKey == 0 || header.Count == 0 || header.Count > entityCount)
                return false;
            if ((header.Flags & ~TypeSectionFormat.EnableBitsFlag) != 0) return false;
            if (sectionKind == SectionKind.SharedComponent &&
                (header.GroupedCount == 0 || header.GroupedCount > header.Count)) return false;
            if (sectionKind == SectionKind.ChunkComponent &&
                (header.GroupedCount < header.Count || header.GroupedCount > entityCount)) return false;
            if (!TypeSectionFormat.TryGetLayout(sectionKind, in header, out var layout) || layout.Length != length)
                return false;

            entry.TypeKey = header.TypeKey;
            entry.SchemaHash = header.SchemaHash;
            entry.Flags = header.Flags;
            entry.RefFieldCount = header.ReferenceCount;
            entry.Count = header.Count;
            entry.ElementSize = header.ElementSize;
            entry.RefOffsetsOffset = payloadOffset + layout.ReferenceOffsets;
            entry.EntityIndicesOffset = payloadOffset + layout.EntityIndices;
            entry.ValuesOffset = payloadOffset + layout.Values;
            if (layout.EnableBits >= 0) entry.EnableBitsOffset = payloadOffset + layout.EnableBits;
            if (layout.ElementCounts >= 0) entry.ElementCountsOffset = payloadOffset + layout.ElementCounts;
            if (sectionKind == SectionKind.SharedComponent) entry.ValueCount = header.GroupedCount;
            else entry.TotalElementCount = header.GroupedCount;
            return true;
        }

        private static bool TryReadBaseSource(byte* data, int payloadOffset, int length, ushort formatVersion, ref SectionEntry entry)
        {
            if (length < BaseSourceFormat.HeaderSize) return false;
            byte* p = data + payloadOffset;
            uint subSceneCount = CanonicalFormat.ReadU32(p);
            uint sourceCount = CanonicalFormat.ReadU32(p + 4);
            uint deltaCount = CanonicalFormat.ReadU32(p + 8);
            uint removedCount = CanonicalFormat.ReadU32(p + 12);
            bool instanceScoped = formatVersion is SaveFormatConstants.InstanceScopedBaseSourceVersion or
                SaveFormatConstants.ExistingSingletonFormatVersion or SaveFormatConstants.FullRestoreFormatVersion;
            int sceneRowSize = BaseSourceFormat.SceneRowSize(instanceScoped);
            long expected = BaseSourceFormat.HeaderSize + (long)sceneRowSize * subSceneCount +
                (long)BaseSourceFormat.SourceRowSize * sourceCount +
                14L * deltaCount + 8L * removedCount;
            entry.LoadedSectionEndsOffset = -1;
            if (formatVersion == SaveFormatConstants.SectionScopedBaseSourceVersion || instanceScoped)
            {
                long sectionIndices = expected + sizeof(uint) * (1L + subSceneCount);
                if (sectionIndices > length) return false;
                uint loadedSections = CanonicalFormat.ReadU32(p + expected);
                long deltaSections = sectionIndices + sizeof(uint) * (long)loadedSections;
                if (deltaSections + sizeof(uint) * (long)deltaCount != length) return false;
                entry.LoadedSectionCount = loadedSections;
                entry.LoadedSectionEndsOffset = payloadOffset + (int)expected + sizeof(uint);
                entry.LoadedSectionIndicesOffset = payloadOffset + (int)sectionIndices;
                entry.DeltaSectionIndicesOffset = payloadOffset + (int)deltaSections;
            }
            else if (expected != length) return false;
            entry.SubSceneCount = subSceneCount;
            entry.SourceCount = sourceCount;
            entry.DeltaCount = deltaCount;
            entry.TotalRemovedCount = removedCount;
            entry.SubScenesOffset = payloadOffset + BaseSourceFormat.HeaderSize;
            entry.InstanceScopedSubScenes = instanceScoped;
            entry.SourcesOffset = entry.SubScenesOffset + (int)((long)sceneRowSize * subSceneCount);
            entry.DeltaEntriesOffset = entry.SourcesOffset + (int)((long)BaseSourceFormat.SourceRowSize * sourceCount);
            entry.RemovedCountsOffset = entry.DeltaEntriesOffset + (int)(12L * deltaCount);
            entry.RemovedTypeKeysOffset = entry.RemovedCountsOffset + (int)(2L * deltaCount);
            return true;
        }

        private static bool IsTypeSection(ushort kind)
        {
            return kind >= (ushort)SectionKind.Component && kind <= (ushort)SectionKind.ChunkComponent;
        }

        private static void SortByTypeKey(NativeArray<SectionEntry> entries)
        {
            int count = entries.Length;
            for (int start = count / 2 - 1; start >= 0; start--) SiftDown(entries, start, count);
            for (int end = count - 1; end > 0; end--)
            {
                SectionEntry root = entries[0];
                entries[0] = entries[end];
                entries[end] = root;
                SiftDown(entries, 0, end);
            }
        }

        private static void SiftDown(NativeArray<SectionEntry> entries, int root, int count)
        {
            while (root < count / 2)
            {
                int child = root * 2 + 1;
                if (child + 1 < count && CompareSectionIndex(entries[child], entries[child + 1]) < 0) child++;
                if (CompareSectionIndex(entries[root], entries[child]) >= 0) return;
                SectionEntry temp = entries[root];
                entries[root] = entries[child];
                entries[child] = temp;
                root = child;
            }
        }

        private static int CompareSectionIndex(in SectionEntry left, in SectionEntry right)
        {
            int byKey = left.TypeKey.CompareTo(right.TypeKey);
            return byKey != 0 ? byKey : left.Kind.CompareTo(right.Kind);
        }
    }
}
