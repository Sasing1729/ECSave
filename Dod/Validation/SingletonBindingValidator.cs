using ECSave;
using ECSave.Codec.Format;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;

namespace ECSave.Dod.Validation
{
    internal static unsafe class SingletonBindingValidator
    {
        internal static bool ValidateSingletonBindings(byte* data, in SectionEntry bindingSection,
            NativeArray<SectionEntry> sections, int entityCount, NativeArray<byte> entityBits)
        {
            byte* payload = data + bindingSection.PayloadOffset;
            int cursor = SingletonBindingsFormat.HeaderSize;
            uint previousEntity = 0;
            for (uint group = 0; group < bindingSection.Count; group++)
            {
                if (!SingletonBindingsFormat.TryReadGroup(payload, bindingSection.Length, ref cursor,
                        out uint entity, out uint typeCount, out int keysOffset, out _) ||
                    entity >= entityCount || (group != 0 && entity <= previousEntity) || !TypeSectionValidator.GetBit(entityBits, (int)entity))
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
    }
}
