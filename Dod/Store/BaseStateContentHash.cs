using System;
using ECSave.Codec.Format;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;

namespace ECSave.Dod.Store
{
    internal struct BaseStateHashRow : IComparable<BaseStateHashRow>
    {
        internal ulong EntityKey, TypeKey;
        internal Bytes16 SchemaHash;
        internal TypeKind Kind;
        internal uint ElementCount;
        internal byte EnableState;
        internal int ValueStart, ValueLength, ReferenceStart, ReferenceCount;

        public int CompareTo(BaseStateHashRow other)
        {
            int entity = EntityKey.CompareTo(other.EntityKey);
            return entity != 0 ? entity : TypeKey.CompareTo(other.TypeKey);
        }
    }

    internal struct BaseStateReference
    {
        internal int Offset;
        internal BaseStateReferenceKind Kind;
        internal byte SourceKind;
        internal Bytes16 Source;
        internal ulong InstanceKey, EntityKey;
        internal StoredPersistentId PersistentId;
    }

    internal enum BaseStateReferenceKind : byte { Unresolved, Null, Source, PersistentId }

    internal struct BaseStateSectionHash : IComparable<BaseStateSectionHash>
    {
        internal int Section;
        internal Bytes16 Hash;

        public int CompareTo(BaseStateSectionHash other) => Section.CompareTo(other.Section);
    }

    internal static unsafe class BaseStateContentHash
    {
        private const uint SectionDomain = 0x31424553;
        private const uint SceneDomain = 0x31434553;

        internal static bool TryHashSection(int section, NativeArray<ulong> entityKeysToSort,
            NativeArray<BaseStateHashRow> rowsToSort, NativeArray<byte> values,
            NativeArray<BaseStateReference>.ReadOnly references, out Bytes16 hash)
        {
            hash = default;
            if (section < 0) return false;

            if (entityKeysToSort.Length > 1) entityKeysToSort.Sort();
            if (rowsToSort.Length > 1) rowsToSort.Sort();
            var writer = new HashWriter(SectionDomain);
            writer.Write((uint)section);
            writer.Write((uint)entityKeysToSort.Length);
            int rowIndex = 0;
            byte* bytes = values.IsCreated ? (byte*)values.GetUnsafeReadOnlyPtr() : null;
            for (int entityIndex = 0; entityIndex < entityKeysToSort.Length; entityIndex++)
            {
                ulong entityKey = entityKeysToSort[entityIndex];
                if (entityIndex != 0 && entityKeysToSort[entityIndex - 1] == entityKey) return false;
                int firstRow = rowIndex;
                while (rowIndex < rowsToSort.Length && rowsToSort[rowIndex].EntityKey == entityKey) rowIndex++;

                writer.Write(entityKey);
                writer.Write((uint)(rowIndex - firstRow));
                ulong previousType = 0;
                for (int index = firstRow; index < rowIndex; index++)
                {
                    var row = rowsToSort[index];
                    if (row.TypeKey <= previousType ||
                        !WriteRow(ref writer, in row, bytes, values.Length, references)) return false;
                    previousType = row.TypeKey;
                }
            }
            if (rowIndex != rowsToSort.Length) return false;
            hash = writer.Digest();
            return true;
        }

        internal static bool TryCombineSections(NativeArray<BaseStateSectionHash> selectedSectionsToSort, out Bytes16 hash)
        {
            hash = default;
            if (selectedSectionsToSort.Length == 0) return true;

            selectedSectionsToSort.Sort();
            var writer = new HashWriter(SceneDomain);
            writer.Write((uint)selectedSectionsToSort.Length);
            int previous = -1;
            foreach (var section in selectedSectionsToSort)
            {
                if (section.Section <= previous) return false;
                writer.Write((uint)section.Section);
                writer.Write(section.Hash);
                previous = section.Section;
            }
            hash = writer.Digest();
            return true;
        }

        private static bool WriteRow(ref HashWriter writer, in BaseStateHashRow row, byte* bytes, int length,
            NativeArray<BaseStateReference>.ReadOnly references)
        {
            if (row.Kind is not (TypeKind.Component or TypeKind.Buffer or TypeKind.SharedComponent) ||
                (row.Kind != TypeKind.Buffer && row.ElementCount != 1) ||
                row.EnableState > 2 || row.ValueLength < 0 || row.ValueStart < 0 || row.ValueStart > length - row.ValueLength ||
                row.ReferenceCount < 0 || row.ReferenceStart < 0 || row.ReferenceStart > references.Length - row.ReferenceCount)
                return false;

            writer.Write(row.TypeKey);
            writer.Write(row.SchemaHash);
            writer.Write((uint)row.Kind);
            writer.Write(row.ElementCount);
            writer.Write((uint)row.EnableState);
            writer.Write((uint)row.ValueLength);
            writer.Write((uint)row.ReferenceCount);
            int cursor = 0;
            for (int index = 0; index < row.ReferenceCount; index++)
            {
                var reference = references[row.ReferenceStart + index];
                if (reference.Offset < cursor || reference.Offset > row.ValueLength - sizeof(uint)) return false;
                writer.Write((uint)(reference.Offset - cursor));
                writer.Write(bytes + row.ValueStart + cursor, reference.Offset - cursor);
                if (!WriteReference(ref writer, in reference)) return false;
                cursor = reference.Offset + sizeof(uint);
            }
            writer.Write(bytes + row.ValueStart + cursor, row.ValueLength - cursor);
            return true;
        }

        private static bool WriteReference(ref HashWriter writer, in BaseStateReference reference)
        {
            writer.Write((uint)reference.Kind);
            switch (reference.Kind)
            {
                case BaseStateReferenceKind.Null:
                    return true;
                case BaseStateReferenceKind.Source:
                    if (reference.SourceKind > 1) return false;
                    writer.Write((uint)reference.SourceKind);
                    writer.Write(reference.Source);
                    writer.Write(reference.InstanceKey);
                    writer.Write(reference.EntityKey);
                    return true;
                case BaseStateReferenceKind.PersistentId:
                    var id = reference.PersistentId;
                    if (id.Kind is not (StoredPersistentIdKind.Explicit or StoredPersistentIdKind.Derived or StoredPersistentIdKind.AutoAssigned))
                        return false;
                    writer.Write((uint)id.Kind);
                    writer.Write(id.IdentityType);
                    writer.Write(id.Low);
                    writer.Write(id.High);
                    return true;
                default:
                    return false;
            }
        }

        private struct HashWriter
        {
            private xxHash3.StreamingState _state;

            internal HashWriter(uint domain)
            {
                _state = new xxHash3.StreamingState(isHash64: false);
                Write(domain);
            }

            internal void Write(uint value)
            {
                byte* bytes = stackalloc byte[sizeof(uint)];
                CanonicalFormat.WriteU32(bytes, value);
                Write(bytes, sizeof(uint));
            }

            internal void Write(ulong value)
            {
                byte* bytes = stackalloc byte[sizeof(ulong)];
                CanonicalFormat.WriteU64(bytes, value);
                Write(bytes, sizeof(ulong));
            }

            internal void Write(Bytes16 value)
            {
                Write(value.Low);
                Write(value.High);
            }

            internal void Write(byte* bytes, int length)
            {
                if (length != 0) _state.Update(bytes, length);
            }

            internal Bytes16 Digest()
            {
                var value = _state.DigestHash128();
                return new Bytes16(((ulong)value.y << 32) | value.x, ((ulong)value.w << 32) | value.z);
            }
        }
    }
}
