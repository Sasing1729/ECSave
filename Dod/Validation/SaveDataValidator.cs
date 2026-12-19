using ECSave;
using ECSave.Codec.Format;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using static ECSave.Dod.Validation.BaseSourceSectionValidator;
using static ECSave.Dod.Validation.SingletonBindingValidator;
using static ECSave.Dod.Validation.TypeSectionValidator;
using static ECSave.Dod.Validation.EntityTableValidator;

namespace ECSave.Dod.Validation
{
    internal static unsafe class SaveDataValidator
    {
        internal static bool ValidateSectionMetadata(NativeArray<byte> data, NativeArray<SectionEntry> sections, uint derivedEntries,
            in ValidationBounds bounds, ValidationScratch scratch, NativeArray<StoredErrorCode> metaErrors)
        {
            if (!HasValidScratch(data, sections, in bounds, scratch, out var scratchError))
            {
                metaErrors[0] = scratchError;
                return false;
            }
            byte* bytes = (byte*)NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(data);
            int baseSourceIndex = -1;
            for (int i = 0; i < sections.Length; i++)
                if (sections[i].Kind == (ushort)SectionKind.BaseSource) baseSourceIndex = i;
            if (baseSourceIndex < 0 && derivedEntries != 0)
            {
                metaErrors[0] = StoredErrorCode.SectionMalformed;
                return false;
            }
            if (baseSourceIndex >= 0 && !ValidateBaseSource(bytes, sections[baseSourceIndex], derivedEntries, out var baseError))
            {
                metaErrors[0] = baseError;
                return false;
            }
            for (int i = 0; i < sections.Length; i++)
            {
                SectionEntry section = sections[i];
                StoredErrorCode error = default;
                switch ((SectionKind)section.Kind)
                {
                    case SectionKind.Component:
                    case SectionKind.Buffer:
                        if (!ValidateEnableBits(bytes, section.EnableBitsOffset, section.Count, (section.Flags & 1) != 0, out error) ||
                            !ValidateReferenceOffsets(bytes, section.RefOffsetsOffset, section.RefFieldCount, section.ElementSize, out error) ||
                            (section.Kind == (ushort)SectionKind.Buffer && !ValidateBufferElementCounts(bytes, section, out error)))
                            metaErrors[1 + i] = error;
                        break;
                    case SectionKind.SharedComponent:
                        if (!ValidateValueIds(bytes, section.ElementCountsOffset, section.Count, section.ValueCount, out error))
                            metaErrors[1 + i] = error;
                        break;
                    case SectionKind.ChunkComponent:
                        if (!ValidateChunkMembers(bytes, section, bounds.EntityCount, scratch.EntityBits, scratch.MembershipBits, out error))
                            metaErrors[1 + i] = error;
                        break;
                    case SectionKind.SingletonBindings:
                        if (!ValidateSingletonBindings(bytes, section, sections, bounds.EntityCount, scratch.EntityBits))
                            metaErrors[1 + i] = StoredErrorCode.SectionMalformed;
                        break;
                }
            }
            return true;
        }

        private static bool HasValidScratch(NativeArray<byte> data, NativeArray<SectionEntry> sections,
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
            return true;
        }

        private static bool ValidateSectionContents(NativeArray<byte> data, NativeArray<SectionEntry> sections, uint derivedEntries,
            in ValidationBounds bounds, ValidationScratch scratch, out StoredErrorCode error)
        {
            if (!HasValidScratch(data, sections, in bounds, scratch, out error)) return false;

            byte* bytes = (byte*)NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(data);
            int baseSourceIndex = -1;
            for (int i = 0; i < sections.Length; i++)
                if (sections[i].Kind == (ushort)SectionKind.BaseSource) baseSourceIndex = i;
            if (baseSourceIndex < 0 && derivedEntries != 0)
            {
                error = StoredErrorCode.SectionMalformed;
                return false;
            }
            if (baseSourceIndex >= 0 && !ValidateBaseSource(bytes, sections[baseSourceIndex], derivedEntries, out error))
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

        internal static bool ValidateAfterChecksum(NativeArray<byte> data, in HeaderInfo header,
            NativeArray<SectionEntry> sections, in ValidationBounds bounds, ValidationScratch scratch,
            out SaveDataView view, out StoredErrorCode error, NativeArray<SavedEntityRecord> rows = default)
        {
            view = default;
            if (!ValidateEntityTable(data, sections, bounds, scratch, out uint derivedCount, out error, rows) ||
                !ValidateSectionContents(data, sections, derivedCount, bounds, scratch, out error)) return false;

            view = new SaveDataView(data, header, sections, rows);
            return true;
        }

    }
}
