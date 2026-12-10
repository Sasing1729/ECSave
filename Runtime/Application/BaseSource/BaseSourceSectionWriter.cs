using System;
using System.Collections.Generic;
using ECSave.Application.Execution;
using ECSave.Application.Pipeline;
using ECSave.Codec.Format;
using ECSave.Dod.Jobs;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;

namespace ECSave.Application.BaseSource
{
    internal readonly struct SavedSubScene
    {
        internal readonly Bytes16 Guid;
        internal readonly ulong InstanceKey;
        internal readonly RestoreMode RestoreMode;
        internal readonly Bytes16 ContentHash;
        internal readonly IReadOnlyList<uint> Sections;

        internal SavedSubScene(Bytes16 guid, ulong instanceKey, RestoreMode restoreMode, Bytes16 contentHash,
            IReadOnlyList<uint> sections)
        {
            Guid = guid;
            InstanceKey = instanceKey;
            RestoreMode = restoreMode;
            ContentHash = contentHash;
            Sections = sections;
        }
    }

    internal readonly struct SavedBaseSource
    {
        internal readonly byte Kind;
        internal readonly Bytes16 Identity;
        internal readonly ulong InstanceKey;

        internal SavedBaseSource(byte kind, Bytes16 identity, ulong instanceKey)
        {
            Kind = kind;
            Identity = identity;
            InstanceKey = instanceKey;
        }
    }

    internal readonly struct SavedBaseDelta
    {
        internal readonly uint SourceIndex;
        internal readonly ulong MemberKey;
        internal readonly uint Section;
        internal readonly IReadOnlyList<ulong> RemovedTypes;

        internal SavedBaseDelta(uint sourceIndex, ulong memberKey, uint section, IReadOnlyList<ulong> removedTypes)
        {
            SourceIndex = sourceIndex;
            MemberKey = memberKey;
            Section = section;
            RemovedTypes = removedTypes;
        }
    }

    internal static unsafe class BaseSourceSectionWriter
    {
        internal static NativeArray<byte> Encode(IReadOnlyList<SavedSubScene> scenes, IReadOnlyList<SavedBaseSource> sources,
            IReadOnlyList<SavedBaseDelta> deltas, BufferScope buffers, out SaveSectionRange range,
            bool requireInstanceScopedSubScenes = false)
        {
            range = default;
            if (scenes.Count == 0 && deltas.Count == 0) return default;
            long sectionCount = 0;
            long removedCount = 0;
            bool instanceScoped = requireInstanceScopedSubScenes;
            foreach (var scene in scenes)
            {
                sectionCount += scene.Sections.Count;
                instanceScoped |= scene.InstanceKey != 0;
            }
            foreach (var delta in deltas)
            {
                if (delta.RemovedTypes.Count > ushort.MaxValue) throw new PipelineFailureException(StoredErrorCode.LimitExceeded);
                removedCount += delta.RemovedTypes.Count;
            }

            int sceneSize = BaseSourceFormat.SceneRowSize(instanceScoped);
            long length = BaseSourceFormat.HeaderSize + (long)sceneSize * scenes.Count +
                (long)BaseSourceFormat.SourceRowSize * sources.Count + 14L * deltas.Count + 8L * removedCount +
                sizeof(uint) * (1L + scenes.Count + sectionCount + deltas.Count);
            if (length > SaveFormatConstants.MaxUncompressedSize)
                throw new PipelineFailureException(StoredErrorCode.LimitExceeded);

            var payload = buffers.AllocateArray<byte>((int)length, NativeArrayOptions.UninitializedMemory);
            byte* cursor = (byte*)payload.GetUnsafePtr();
            WriteCount(ref cursor, (uint)scenes.Count);
            WriteCount(ref cursor, (uint)sources.Count);
            WriteCount(ref cursor, (uint)deltas.Count);
            WriteCount(ref cursor, (uint)removedCount);
            foreach (var scene in scenes)
            {
                WriteIdentity(ref cursor, scene.Guid);
                if (instanceScoped) WriteKey(ref cursor, scene.InstanceKey);
                bool loaded = scene.Sections.Count != 0;
                *cursor++ = loaded ? (byte)1 : (byte)0;
                *cursor++ = (byte)scene.RestoreMode;
                WriteIdentity(ref cursor, loaded ? scene.ContentHash : default);
            }
            foreach (var source in sources)
            {
                *cursor++ = source.Kind;
                WriteIdentity(ref cursor, source.Identity);
                WriteKey(ref cursor, source.InstanceKey);
            }
            foreach (var delta in deltas)
            {
                WriteCount(ref cursor, delta.SourceIndex);
                WriteKey(ref cursor, delta.MemberKey);
            }
            foreach (var delta in deltas)
            {
                CanonicalFormat.WriteU16(cursor, (ushort)delta.RemovedTypes.Count);
                cursor += sizeof(ushort);
            }
            foreach (var delta in deltas)
                foreach (ulong key in delta.RemovedTypes)
                    WriteKey(ref cursor, key);

            WriteCount(ref cursor, (uint)sectionCount);
            uint end = 0;
            foreach (var scene in scenes)
            {
                end += (uint)scene.Sections.Count;
                WriteCount(ref cursor, end);
            }
            foreach (var scene in scenes)
                foreach (uint section in scene.Sections)
                    WriteCount(ref cursor, section);
            foreach (var delta in deltas)
                WriteCount(ref cursor, delta.Section);

            range = new SaveSectionRange
            {
                Kind = SectionKind.BaseSource, Length = payload.Length, InstanceScopedSubScenes = instanceScoped
            };
            return payload;
        }

        private static void WriteCount(ref byte* cursor, uint value)
        {
            CanonicalFormat.WriteU32(cursor, value);
            cursor += sizeof(uint);
        }

        private static void WriteIdentity(ref byte* cursor, Bytes16 value)
        {
            WriteKey(ref cursor, value.Low);
            WriteKey(ref cursor, value.High);
        }

        private static void WriteKey(ref byte* cursor, ulong value)
        {
            CanonicalFormat.WriteU64(cursor, value);
            cursor += sizeof(ulong);
        }
    }
}
