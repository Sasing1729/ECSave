using ECSave.Codec.Format;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;

namespace ECSave.Dod.Validation
{
    internal struct SavedDeltaLocation
    {
        internal int EntityIndex;
        internal byte SourceKind;
        internal Bytes16 Source;
        internal ulong InstanceKey;
        internal ulong MemberKey;
        internal uint Section;
        internal int RemovedTypesOffset;
        internal int RemovedTypeCount;
    }

    internal static unsafe class BaseSourceDeltaReader
    {
        internal static bool TryRead(in SaveDataView data, NativeArray<SavedEntityRecord>.ReadOnly entities,
            NativeArray<SavedDeltaLocation> destination)
        {
            foreach (var section in data.Sections)
            {
                if (section.Kind != (ushort)SectionKind.BaseSource) continue;
                if (section.LoadedSectionEndsOffset < 0 || section.DeltaCount != destination.Length) return false;
                byte* bytes = (byte*)data.Bytes.GetUnsafeReadOnlyPtr();
                int delta = 0;
                int removed = section.RemovedTypeKeysOffset;
                for (int index = 0; index < entities.Length; index++)
                {
                    if (entities[index].StateMarker == 0) continue;
                    if (delta == destination.Length) return false;
                    byte* row = bytes + section.DeltaEntriesOffset + delta * 12;
                    uint sourceIndex = CanonicalFormat.ReadU32(row);
                    byte* source = bytes + section.SourcesOffset + sourceIndex * BaseSourceFormat.SourceRowSize;
                    int count = CanonicalFormat.ReadU16(bytes + section.RemovedCountsOffset + delta * sizeof(ushort));
                    destination[delta] = new SavedDeltaLocation
                    {
                        EntityIndex = index,
                        SourceKind = source[0],
                        Source = new Bytes16(CanonicalFormat.ReadU64(source + 1), CanonicalFormat.ReadU64(source + 9)),
                        InstanceKey = CanonicalFormat.ReadU64(source + 17),
                        MemberKey = CanonicalFormat.ReadU64(row + sizeof(uint)),
                        Section = CanonicalFormat.ReadU32(bytes + section.DeltaSectionIndicesOffset + delta * sizeof(uint)),
                        RemovedTypesOffset = removed,
                        RemovedTypeCount = count,
                    };
                    removed += count * sizeof(ulong);
                    delta++;
                }
                return delta == destination.Length;
            }
            return destination.Length == 0;
        }
    }
}
