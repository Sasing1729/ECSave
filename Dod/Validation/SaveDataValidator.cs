using ECSave;
using ECSave.Codec.Format;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;

namespace ECSave.Dod.Validation
{
    /// <summary>Parses untrusted SaveData headers without allocating or reading beyond the input.</summary>
    internal static unsafe class SaveDataValidator
    {
        public static bool ReadSections(byte* data, int length, in HeaderInfo header,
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
                if (kind < (ushort)SectionKind.EntityTable || kind > (ushort)SectionKind.SingletonBindings ||
                    payloadEnd > length || payloadEnd > int.MaxValue || kind < previousKind)
                {
                    error = kind < (ushort)SectionKind.EntityTable || kind > (ushort)SectionKind.SingletonBindings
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
                    if (header.FormatVersion != SaveFormatConstants.ExistingSingletonFormatVersion || kind == previousKind ||
                        !SingletonBindingsFormat.TryReadHeader(data + payloadStart, entry.Length, out entry.Count))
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
                    previousKind != (ushort)SectionKind.SingletonBindings))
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
                SaveFormatConstants.ExistingSingletonFormatVersion;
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

        public static bool ReadHeader(byte* data, int length, out HeaderInfo header, out StoredErrorCode error,
            bool requireSupportedFormat = false)
        {
            header = default;
            error = default;
            if (data == null || length < 4 || CanonicalFormat.ReadU32(data) != SaveFormatConstants.MagicSaveData)
            {
                error = StoredErrorCode.BadMagic;
                return false;
            }
            if (length > SaveFormatConstants.MaxUncompressedSize)
            {
                error = StoredErrorCode.LimitExceeded;
                return false;
            }
            if (requireSupportedFormat && length >= SaveDataFrameFormat.VersionPrefixSize &&
                SaveDataFrameFormat.FormatVersion(data) is not (SaveFormatConstants.CoreFormatVersion or
                    SaveFormatConstants.SectionScopedBaseSourceVersion or SaveFormatConstants.InstanceScopedBaseSourceVersion or
                    SaveFormatConstants.ExistingSingletonFormatVersion))
            {
                error = StoredErrorCode.UnsupportedFormat;
                return false;
            }
            if (length < SaveFormatConstants.HeaderFixedSize)
            {
                error = StoredErrorCode.BoundsExceeded;
                return false;
            }

            ushort identityLength = SaveDataFrameFormat.WorldIdentityLength(data);
            if (identityLength > SaveFormatConstants.MaxWorldIdentityBytes)
            {
                error = StoredErrorCode.LimitExceeded;
                return false;
            }

            int sectionsOffset = SaveDataFrameFormat.SectionsOffset(identityLength);
            if (length < sectionsOffset)
            {
                error = StoredErrorCode.BoundsExceeded;
                return false;
            }
            ushort sectionCount = SaveDataFrameFormat.SectionCount(data, identityLength);
            if (sectionCount == 0)
            {
                error = StoredErrorCode.SectionMalformed;
                return false;
            }

            header = new HeaderInfo
            {
                FormatVersion = SaveDataFrameFormat.FormatVersion(data),
                GameDataVersion = SaveDataFrameFormat.GameDataVersion(data),
                WorldIdentityLength = identityLength,
                SectionCount = sectionCount,
                WorldIdentityOffset = SaveDataFrameFormat.WorldIdentityOffset,
                SectionsOffset = sectionsOffset,
                ChecksumOffset = SaveDataFrameFormat.ChecksumOffset(identityLength),
            };
            return true;
        }

        public static bool ValidateChecksum(byte* data, int length, in HeaderInfo header,
            byte* scratch, out StoredErrorCode error)
        {
            error = default;
            if (data == null || length < SaveFormatConstants.HeaderFixedSize ||
                header.ChecksumOffset < 0 || header.ChecksumOffset > length - 4)
            {
                error = StoredErrorCode.BoundsExceeded;
                return false;
            }

            if (!Checksum.TryCompute(new Xxh3Hasher(), data, length, header.ChecksumOffset, scratch, out uint actual))
            {
                error = StoredErrorCode.LimitExceeded;
                return false;
            }
            uint expected = CanonicalFormat.ReadU32(data + header.ChecksumOffset);
            if (actual != expected)
            {
                error = StoredErrorCode.BadChecksum;
                return false;
            }
            return true;
        }

        public static bool ValidateEntityTable(NativeArray<byte> data, NativeArray<SectionEntry> sections,
            in ValidationBounds bounds, ValidationScratch scratch, out StoredErrorCode error)
        {
            error = default;
            long requiredBitBytes = (bounds.EntityCount + 7L) / 8L;
            if (!data.IsCreated || !sections.IsCreated || bounds.EntityCount < 0 || bounds.PiCount < 0 ||
                requiredBitBytes > int.MaxValue || scratch.EntityBits.Length != requiredBitBytes ||
                (requiredBitBytes > 0 && !scratch.EntityBits.IsCreated) ||
                (bounds.PiCount > 0 && (!scratch.PiKeys.IsCreated || scratch.PiKeys.Length != bounds.PiCount)))
            {
                error = StoredErrorCode.BoundsExceeded;
                return false;
            }

            int tableIndex = -1;
            for (int i = 0; i < sections.Length; i++)
                if (sections[i].Kind == (ushort)SectionKind.EntityTable) { tableIndex = i; break; }
            if (tableIndex < 0)
            {
                error = StoredErrorCode.SectionMalformed;
                return false;
            }

            for (int i = 0; i < scratch.EntityBits.Length; i++) scratch.EntityBits[i] = 0;
            SectionEntry table = sections[tableIndex];
            if (table.PayloadOffset < 0 || table.Length < EntityTableFormat.HeaderSize || table.PayloadOffset > data.Length - table.Length)
            {
                error = StoredErrorCode.BoundsExceeded;
                return false;
            }
            byte* bytes = (byte*)NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(data);
            int cursor = table.PayloadOffset + EntityTableFormat.HeaderSize;
            int piIndex = 0;
            uint logicalEntityId = 0;
            bool sawEntityWithoutPi = false;
            StoredPersistentId previousPi = default;
            bool hasPreviousPi = false;

            for (int entityIndex = 0; entityIndex < bounds.EntityCount; entityIndex++)
            {
                if (!SavedEntityRecord.TryRead(bytes, ref cursor, table.PayloadOffset + table.Length, out var record))
                {
                    error = StoredErrorCode.SectionMalformed;
                    return false;
                }
                var id = record.Id;
                byte exists = record.Exists;
                byte stateMarker = record.StateMarker;
                var kind = id.Kind;
                if (!id.IsValid)
                {
                    sawEntityWithoutPi = true;
                    if (record.LogicalId != logicalEntityId++ || exists != 1 || stateMarker != 0)
                    {
                        error = StoredErrorCode.SectionMalformed;
                        return false;
                    }
                }
                else
                {
                    if (sawEntityWithoutPi)
                    {
                        error = StoredErrorCode.SectionMalformed;
                        return false;
                    }
                    if (exists > 1 || (kind != StoredPersistentIdKind.Explicit && id.IdentityType != 0) ||
                        (kind == StoredPersistentIdKind.Explicit && id.IdentityType == 0) ||
                        stateMarker != (kind == StoredPersistentIdKind.Derived ? 1 : 0))
                    {
                        error = StoredErrorCode.SectionMalformed;
                        return false;
                    }
                    if (hasPreviousPi && previousPi.CompareTo(id) == 0)
                    {
                        error = StoredErrorCode.PiDuplicate;
                        return false;
                    }
                    if (hasPreviousPi && previousPi.CompareTo(id) > 0)
                    {
                        error = StoredErrorCode.SectionMalformed;
                        return false;
                    }
                    previousPi = id;
                    hasPreviousPi = true;
                    if (piIndex >= bounds.PiCount)
                    {
                        error = StoredErrorCode.SectionMalformed;
                        return false;
                    }
                    scratch.PiKeys[piIndex++] = id;
                }

                if (exists != 0)
                    scratch.EntityBits[entityIndex >> 3] |= (byte)(1 << (entityIndex & 7));
            }

            if (cursor != table.PayloadOffset + table.Length || piIndex != bounds.PiCount)
            {
                error = StoredErrorCode.SectionMalformed;
                return false;
            }
            if (bounds.PiCount > 1)
            {
                SortPersistentIds(scratch.PiKeys);
                for (int i = 1; i < scratch.PiKeys.Length; i++)
                {
                    if (scratch.PiKeys[i - 1] == scratch.PiKeys[i])
                    {
                        error = StoredErrorCode.PiDuplicate;
                        return false;
                    }
                }
            }
            return true;
        }

        public static bool ValidateSectionContents(NativeArray<byte> data, NativeArray<SectionEntry> sections,
            in ValidationBounds bounds, ValidationScratch scratch, out StoredErrorCode error)
        {
            error = default;
            if (!data.IsCreated || !sections.IsCreated)
            {
                error = StoredErrorCode.BoundsExceeded;
                return false;
            }
            int bitBytes = (bounds.EntityCount + 7) / 8;
            if (scratch.EntityBits.Length != bitBytes || (bitBytes > 0 && !scratch.EntityBits.IsCreated) ||
                scratch.MembershipBits.Length != bitBytes || (bitBytes > 0 && !scratch.MembershipBits.IsCreated))
            {
                error = StoredErrorCode.BoundsExceeded;
                return false;
            }

            byte* bytes = (byte*)NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(data);
            int baseSourceIndex = -1;
            int entityTableIndex = -1;
            for (int i = 0; i < sections.Length; i++)
            {
                if (sections[i].Kind == (ushort)SectionKind.BaseSource) baseSourceIndex = i;
                if (sections[i].Kind == (ushort)SectionKind.EntityTable) entityTableIndex = i;
            }
            if (entityTableIndex < 0)
            {
                error = StoredErrorCode.SectionMalformed;
                return false;
            }
            SectionEntry entityTable = sections[entityTableIndex];
            int entityCursor = entityTable.PayloadOffset + EntityTableFormat.HeaderSize;
            uint derivedEntries = 0;
            for (int entity = 0; entity < bounds.EntityCount; entity++)
            {
                byte kind = bytes[entityCursor++];
                entityCursor += kind == 0 ? 4 : 24;
                entityCursor += 2; // Exists and StateMarker
                if (kind == (byte)StoredPersistentIdKind.Derived) derivedEntries++;
            }
            if (baseSourceIndex < 0 && derivedEntries != 0)
            {
                error = StoredErrorCode.SectionMalformed;
                return false;
            }
            if (baseSourceIndex >= 0 && !ValidateBaseSource(bytes, sections, sections[baseSourceIndex], bounds, out error))
                return false;
            for (int i = 0; i < sections.Length; i++)
            {
                SectionEntry section = sections[i];
                switch ((SectionKind)section.Kind)
                {
                    case SectionKind.Component:
                    case SectionKind.Buffer:
                        if (!ValidateRowIndices(bytes, section.EntityIndicesOffset, section.Count,
                            bounds.EntityCount, scratch.EntityBits, out error)) return false;
                        if (!ValidateEnableBits(bytes, section.EnableBitsOffset, section.Count,
                            (section.Flags & 1) != 0, out error)) return false;
                        if (!ValidateReferenceOffsets(bytes, section.RefOffsetsOffset,
                            section.RefFieldCount, section.ElementSize, out error)) return false;
                        if (section.Kind == (ushort)SectionKind.Buffer &&
                            !ValidateBufferElementCounts(bytes, section, out error)) return false;
                        uint valueCount = section.Kind == (ushort)SectionKind.Component
                            ? section.Count : section.TotalElementCount;
                        if (!ValidateReferences(bytes, section.ValuesOffset, valueCount, section.ElementSize,
                            bytes + section.RefOffsetsOffset, section.RefFieldCount, bounds.EntityCount, out error)) return false;
                        break;

                    case SectionKind.SharedComponent:
                        if (!ValidateRowIndices(bytes, section.EntityIndicesOffset, section.Count,
                            bounds.EntityCount, scratch.EntityBits, out error)) return false;
                        if (!ValidateValueIds(bytes, section.ElementCountsOffset, section.Count,
                            section.ValueCount, out error)) return false;
                        break;

                    case SectionKind.ChunkComponent:
                        if (!ValidateChunkMembers(bytes, section, bounds.EntityCount, scratch.EntityBits,
                            scratch.MembershipBits, out error)) return false;
                        break;

                    case SectionKind.FilterMatch:
                        if (!ValidateFilterBits(bytes, section, bounds.EntityCount, scratch.EntityBits, out error))
                            return false;
                        break;
                    case SectionKind.SingletonBindings:
                        if (!ValidateSingletonBindings(bytes, section, sections, bounds.EntityCount, scratch.EntityBits))
                        {
                            error = StoredErrorCode.SectionMalformed;
                            return false;
                        }
                        break;
                }
            }
            return true;
        }

        private static bool ValidateBaseSource(byte* data, NativeArray<SectionEntry> sections, SectionEntry section, in ValidationBounds bounds,
            out StoredErrorCode error)
        {
            error = StoredErrorCode.SectionMalformed;
            if ((section.SubSceneCount == 0 && section.DeltaCount == 0) ||
                (section.DeltaCount > 0 && section.SourceCount == 0)) return false;

            bool instanceScoped = section.InstanceScopedSubScenes;
            int stateOffset = BaseSourceFormat.StateOffset(instanceScoped);
            int sceneRowSize = BaseSourceFormat.SceneRowSize(instanceScoped);
            bool hasExplicitInstance = false;
            for (uint i = 0; i < section.SubSceneCount; i++)
            {
                byte* current = BaseSourceFormat.SceneRow(data, section.SubScenesOffset, i, instanceScoped);
                ulong instanceKey = BaseSourceFormat.SceneInstanceKey(current, instanceScoped);
                hasExplicitInstance |= instanceKey != 0;
                byte state = current[stateOffset];
                if (state > 1 || current[stateOffset + 1] > 1) return false;
                if (state == 0)
                    for (int b = stateOffset + 2; b < sceneRowSize; b++)
                        if (current[b] != 0) return false;
                if (i > 0 && CompareSubScene(current - sceneRowSize, current, instanceKey, instanceScoped) >= 0)
                    return false;
            }
            if (SaveDataFrameFormat.FormatVersion(data) == SaveFormatConstants.InstanceScopedBaseSourceVersion &&
                !hasExplicitInstance) return false;
            bool scoped = section.LoadedSectionEndsOffset >= 0;
            if (scoped && !ValidateLoadedSections(data, in section)) return false;

            // Source order is (kind, identity bytes, instance key); SubScene sources must name a listed scene.
            for (uint i = 0; i < section.SourceCount; i++)
            {
                byte* current = data + section.SourcesOffset + (long)i * BaseSourceFormat.SourceRowSize;
                byte kind = current[0];
                ulong instanceKey = CanonicalFormat.ReadU64(current + 17);
                if (kind > 1 || (kind == 0 && !instanceScoped && instanceKey != 0)) return false;
                if (kind == 0)
                {
                    int scene = FindSubScene(data, in section, current + 1, instanceKey);
                    if (scene < 0 || (scoped && !IsSubSceneLoaded(data, in section, scene)))
                        return false;
                }
                if (i > 0 && CompareSources(current - BaseSourceFormat.SourceRowSize, current) >= 0) return false;
            }

            SectionEntry table = default;
            bool hasTable = false;
            for (int i = 0; i < sections.Length; i++)
                if (sections[i].Kind == (ushort)SectionKind.EntityTable) { table = sections[i]; hasTable = true; break; }
            if (!hasTable) return false;
            int entityCursor = table.PayloadOffset + EntityTableFormat.HeaderSize;
            uint derivedCount = 0;
            for (int i = 0; i < bounds.EntityCount; i++)
            {
                byte kind = data[entityCursor++];
                entityCursor += kind == 0 ? 4 : 24;
                entityCursor += 2; // Exists and StateMarker
                if (kind == (byte)StoredPersistentIdKind.Derived) derivedCount++;
            }
            if (derivedCount != section.DeltaCount) return false;

            ulong removedSum = 0;
            uint keyIndex = 0;
            for (uint delta = 0; delta < section.DeltaCount; delta++)
            {
                byte* entry = data + section.DeltaEntriesOffset + (long)delta * 12;
                uint sourceIndex = CanonicalFormat.ReadU32(entry);
                if (sourceIndex >= section.SourceCount ||
                    (scoped && !ValidateDeltaSection(data, in section, delta, sourceIndex))) return false;
                ushort count = CanonicalFormat.ReadU16(data + section.RemovedCountsOffset + (long)delta * 2);
                removedSum += count;
                if (removedSum > section.TotalRemovedCount) return false;
                ulong previousKey = 0;
                for (uint j = 0; j < count; j++)
                {
                    ulong key = CanonicalFormat.ReadU64(data + section.RemovedTypeKeysOffset + (long)keyIndex++ * 8);
                    if (key == 0 || (j > 0 && key <= previousKey)) return false;
                    previousKey = key;
                }
            }
            if (removedSum != section.TotalRemovedCount || keyIndex != section.TotalRemovedCount) return false;
            error = default;
            return true;
        }

        private static bool ValidateLoadedSections(byte* data, in SectionEntry section)
        {
            uint start = 0;
            for (uint scene = 0; scene < section.SubSceneCount; scene++)
            {
                uint end = CanonicalFormat.ReadU32(data + section.LoadedSectionEndsOffset + (long)scene * sizeof(uint));
                if (end < start || end > section.LoadedSectionCount ||
                    (end != start) != IsSubSceneLoaded(data, in section, scene)) return false;
                uint previous = 0;
                for (uint index = start; index < end; index++)
                {
                    uint value = CanonicalFormat.ReadU32(data + section.LoadedSectionIndicesOffset + (long)index * sizeof(uint));
                    if (value > int.MaxValue || (index != start && value <= previous)) return false;
                    previous = value;
                }
                start = end;
            }
            return start == section.LoadedSectionCount;
        }

        private static bool IsSubSceneLoaded(byte* data, in SectionEntry section, long scene) =>
            BaseSourceFormat.SceneRow(data, section.SubScenesOffset, scene, section.InstanceScopedSubScenes)
                [BaseSourceFormat.StateOffset(section.InstanceScopedSubScenes)] == 1;

        private static int CompareSubScene(byte* row, byte* guid, ulong instanceKey, bool instanceScoped)
        {
            int order = CompareBytes(row, guid, BaseSourceFormat.SceneGuidSize);
            return order == 0 ? BaseSourceFormat.SceneInstanceKey(row, instanceScoped).CompareTo(instanceKey) : order;
        }

        private static int FindSubScene(byte* data, in SectionEntry section, byte* guid, ulong instanceKey)
        {
            int start = 0;
            int end = (int)section.SubSceneCount;
            while (start < end)
            {
                int index = start + (end - start) / 2;
                byte* row = BaseSourceFormat.SceneRow(data, section.SubScenesOffset, index, section.InstanceScopedSubScenes);
                int order = CompareSubScene(row, guid, instanceKey, section.InstanceScopedSubScenes);
                if (order == 0) return index;
                if (order < 0) start = index + 1;
                else end = index;
            }
            return -1;
        }

        private static bool ValidateDeltaSection(byte* data, in SectionEntry section, uint delta, uint sourceIndex)
        {
            uint savedSection = CanonicalFormat.ReadU32(data + section.DeltaSectionIndicesOffset + (long)delta * sizeof(uint));
            byte* source = data + section.SourcesOffset + (long)sourceIndex * BaseSourceFormat.SourceRowSize;
            if (source[0] != 0) return savedSection == uint.MaxValue;
            int scene = FindSubScene(data, in section, source + 1, CanonicalFormat.ReadU64(source + 17));
            if (scene < 0) return false;
            byte* sceneEnd = data + section.LoadedSectionEndsOffset + scene * sizeof(uint);
            uint start = scene == 0 ? 0 : CanonicalFormat.ReadU32(sceneEnd - sizeof(uint));
            uint end = CanonicalFormat.ReadU32(sceneEnd);
            while (start < end)
            {
                uint index = start + (end - start) / 2;
                uint value = CanonicalFormat.ReadU32(data + section.LoadedSectionIndicesOffset + (long)index * sizeof(uint));
                if (value == savedSection) return true;
                if (value < savedSection) start = index + 1;
                else end = index;
            }
            return false;
        }

        private static int CompareSources(byte* a, byte* b)
        {
            int c = a[0].CompareTo(b[0]);
            if (c != 0) return c;
            c = CompareBytes(a + 1, b + 1, 16);
            return c != 0 ? c : CanonicalFormat.ReadU64(a + 17).CompareTo(CanonicalFormat.ReadU64(b + 17));
        }

        private static int CompareBytes(byte* a, byte* b, int count)
        {
            for (int i = 0; i < count; i++)
            {
                int c = a[i].CompareTo(b[i]);
                if (c != 0) return c;
            }
            return 0;
        }

        public static bool Validate(NativeArray<byte> data, in HeaderInfo header,
            NativeArray<SectionEntry> sections, in ValidationBounds bounds, ValidationScratch scratch,
            out SaveDataView view, out StoredErrorCode error)
        {
            view = default;
            error = default;
            if (!data.IsCreated || !sections.IsCreated || !scratch.ChecksumBytes.IsCreated ||
                scratch.ChecksumBytes.Length < System.Math.Min(data.Length, Checksum.BlockSize))
            {
                error = StoredErrorCode.BoundsExceeded;
                return false;
            }

            byte* bytes = (byte*)NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(data);
            byte* checksumScratch = (byte*)NativeArrayUnsafeUtility.GetUnsafePtr(scratch.ChecksumBytes);
            if (!ValidateChecksum(bytes, data.Length, header, checksumScratch, out error) ||
                !ValidateEntityTable(data, sections, bounds, scratch, out error) ||
                !ValidateSectionContents(data, sections, bounds, scratch, out error)) return false;

            view = new SaveDataView(data, header, sections);
            return true;
        }

        private static bool ValidateSingletonBindings(byte* data, in SectionEntry bindingSection,
            NativeArray<SectionEntry> sections, int entityCount, NativeArray<byte> entityBits)
        {
            byte* payload = data + bindingSection.PayloadOffset;
            int cursor = SingletonBindingsFormat.HeaderSize;
            uint previousEntity = 0;
            for (uint group = 0; group < bindingSection.Count; group++)
            {
                if (!SingletonBindingsFormat.TryReadGroup(payload, bindingSection.Length, ref cursor,
                        out uint entity, out uint typeCount, out int keysOffset, out _) ||
                    entity >= entityCount || (group != 0 && entity <= previousEntity) || !GetBit(entityBits, (int)entity))
                    return false;

                ulong previousKey = 0;
                for (uint type = 0; type < typeCount; type++)
                {
                    ulong key = CanonicalFormat.ReadU64(payload + keysOffset + (long)type * SingletonBindingsFormat.TypeKeySize);
                    if (key <= previousKey || !HasSingletonComponentRow(data, sections, key, entity)) return false;
                    previousKey = key;
                }
                previousEntity = entity;
            }
            return cursor == bindingSection.Length;
        }

        private static bool HasSingletonComponentRow(byte* data, NativeArray<SectionEntry> sections, ulong key, uint entity)
        {
            int lower = 0;
            int upper = sections.Length;
            while (lower < upper)
            {
                int middle = lower + (upper - lower) / 2;
                if (sections[middle].TypeKey < key) lower = middle + 1;
                else upper = middle;
            }
            for (int i = lower; i < sections.Length && sections[i].TypeKey == key; i++)
            {
                var section = sections[i];
                if (section.Kind == (ushort)SectionKind.Component)
                    return section.Count == 1 && CanonicalFormat.ReadU32(data + section.EntityIndicesOffset) == entity;
            }
            return false;
        }

        private static bool ValidateRowIndices(byte* data, int offset, uint count, int entityCount,
            NativeArray<byte> entityBits, out StoredErrorCode error)
        {
            error = StoredErrorCode.SectionMalformed;
            uint previous = 0;
            for (uint i = 0; i < count; i++)
            {
                uint entityIndex = CanonicalFormat.ReadU32(data + offset + (long)i * 4);
                if (entityIndex >= entityCount || (i > 0 && entityIndex <= previous) ||
                    !GetBit(entityBits, (int)entityIndex)) return false;
                previous = entityIndex;
            }
            error = default;
            return true;
        }

        private static bool ValidateEnableBits(byte* data, int offset, uint count, bool present, out StoredErrorCode error)
        {
            error = default;
            if (!present || count == 0 || (count & 7) == 0) return true;
            int lastByte = offset + (int)((count - 1) >> 3);
            int usedBits = (int)(count & 7);
            byte unusedMask = (byte)~((1 << usedBits) - 1);
            if ((data[lastByte] & unusedMask) != 0)
            {
                error = StoredErrorCode.SectionMalformed;
                return false;
            }
            return true;
        }

        private static bool ValidateReferenceOffsets(byte* data, int offset, ushort count, uint elementSize,
            out StoredErrorCode error)
        {
            error = StoredErrorCode.RefOffsetsMismatch;
            uint previousEnd = 0;
            for (int i = 0; i < count; i++)
            {
                uint fieldOffset = CanonicalFormat.ReadU32(data + offset + i * 4);
                if (fieldOffset > elementSize || elementSize - fieldOffset < 4 ||
                    (i > 0 && fieldOffset < previousEnd)) return false;
                previousEnd = fieldOffset + 4;
            }
            error = default;
            return true;
        }

        private static bool ValidateReferences(byte* data, int valuesOffset, uint valueCount, uint elementSize,
            byte* refOffsets, ushort refCount, int entityCount, out StoredErrorCode error)
        {
            error = StoredErrorCode.RefOutOfRange;
            for (uint row = 0; row < valueCount; row++)
            {
                byte* value = data + valuesOffset + (long)row * elementSize;
                for (int field = 0; field < refCount; field++)
                {
                    uint offset = CanonicalFormat.ReadU32(refOffsets + field * 4);
                    uint referenceId = CanonicalFormat.ReadU32(value + offset);
                    if (!ReferenceIdFormat.IsInRange(referenceId, entityCount)) return false;
                }
            }
            error = default;
            return true;
        }

        private static bool ValidateBufferElementCounts(byte* data, SectionEntry section, out StoredErrorCode error)
        {
            error = StoredErrorCode.SectionMalformed;
            ulong total = 0;
            for (uint i = 0; i < section.Count; i++)
                total += CanonicalFormat.ReadU32(data + section.ElementCountsOffset + (long)i * 4);
            if (total != section.TotalElementCount) return false;
            error = default;
            return true;
        }

        private static bool ValidateValueIds(byte* data, int offset, uint count, uint valueCount, out StoredErrorCode error)
        {
            error = StoredErrorCode.SectionMalformed;
            uint nextValueId = 0;
            for (uint i = 0; i < count; i++)
            {
                uint id = CanonicalFormat.ReadU32(data + offset + (long)i * 4);
                if (id >= valueCount || id > nextValueId) return false;
                if (id == nextValueId) nextValueId++;
            }
            if (nextValueId != valueCount) return false;
            error = default;
            return true;
        }

        private static bool ValidateChunkMembers(byte* data, SectionEntry section, int entityCount,
            NativeArray<byte> entityBits, NativeArray<byte> membershipBits, out StoredErrorCode error)
        {
            error = StoredErrorCode.SectionMalformed;
            for (int i = 0; i < membershipBits.Length; i++) membershipBits[i] = 0;
            ulong totalMembers = 0;
            uint previousGroupFirst = 0;
            for (uint group = 0; group < section.Count; group++)
            {
                uint memberCount = CanonicalFormat.ReadU32(data + section.ElementCountsOffset + (long)group * 4);
                if (memberCount == 0) return false;
                totalMembers += memberCount;
                if (totalMembers > section.TotalElementCount) return false;

                uint first = 0;
                uint previous = 0;
                for (uint member = 0; member < memberCount; member++)
                {
                    uint entityIndex = CanonicalFormat.ReadU32(data + section.EntityIndicesOffset +
                        ((long)totalMembers - memberCount + member) * 4);
                    if (entityIndex >= entityCount || !GetBit(entityBits, (int)entityIndex) ||
                        (member > 0 && entityIndex <= previous) || GetBit(membershipBits, (int)entityIndex)) return false;
                    if (member == 0) first = entityIndex;
                    previous = entityIndex;
                    SetBit(membershipBits, (int)entityIndex);
                }
                if (group > 0 && first <= previousGroupFirst) return false;
                previousGroupFirst = first;
            }
            if (totalMembers != section.TotalElementCount) return false;
            error = default;
            return true;
        }

        private static bool ValidateFilterBits(byte* data, SectionEntry section, int entityCount,
            NativeArray<byte> entityBits, out StoredErrorCode error)
        {
            error = StoredErrorCode.SectionMalformed;
            int byteCount = (entityCount + 7) / 8;
            if (section.Length != 8 + byteCount) return false;
            byte* bits = data + section.PayloadOffset + 8;
            bool anySet = false;
            for (int i = 0; i < entityCount; i++)
            {
                bool set = (bits[i >> 3] & (1 << (i & 7))) != 0;
                if (set && !GetBit(entityBits, i)) return false;
                anySet |= set;
            }
            int used = entityCount & 7;
            if (used != 0 && byteCount > 0 && (bits[byteCount - 1] & (byte)~((1 << used) - 1)) != 0)
                return false;
            if (!anySet) return false;
            error = default;
            return true;
        }

        private static bool GetBit(NativeArray<byte> bits, int index) =>
            (bits[index >> 3] & (1 << (index & 7))) != 0;

        private static void SetBit(NativeArray<byte> bits, int index)
        {
            bits[index >> 3] |= (byte)(1 << (index & 7));
        }

        private static void SortPersistentIds(NativeArray<StoredPersistentId> values)
        {
            int count = values.Length;
            for (int start = count / 2 - 1; start >= 0; start--) SiftDownPersistentIds(values, start, count);
            for (int end = count - 1; end > 0; end--)
            {
                StoredPersistentId root = values[0];
                values[0] = values[end];
                values[end] = root;
                SiftDownPersistentIds(values, 0, end);
            }
        }

        private static void SiftDownPersistentIds(NativeArray<StoredPersistentId> values, int root, int count)
        {
            while (root < count / 2)
            {
                int child = root * 2 + 1;
                if (child + 1 < count && values[child].CompareTo(values[child + 1]) < 0) child++;
                if (values[root].CompareTo(values[child]) >= 0) return;
                StoredPersistentId temp = values[root];
                values[root] = values[child];
                values[child] = temp;
                root = child;
            }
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
