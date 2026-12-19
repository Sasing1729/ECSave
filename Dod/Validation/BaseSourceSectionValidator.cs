using ECSave;
using ECSave.Codec.Format;

namespace ECSave.Dod.Validation
{
    internal static unsafe class BaseSourceSectionValidator
    {
        internal static bool ValidateBaseSource(byte* data, SectionEntry section, uint derivedCount,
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
    }
}
