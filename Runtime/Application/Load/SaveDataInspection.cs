using System;
using System.IO;
using System.Text;
using System.Threading;
using ECSave.Application.Execution;
using ECSave.Application.Pipeline;
using Unity.Collections;

namespace ECSave.Application.Load
{
    internal sealed class InspectionFormatVersionException : Exception
    {
        internal ushort FormatVersion { get; }
        internal ushort OldestSupported => SaveFormatConstants.CoreFormatVersion;
        internal ushort NewestSupported => SaveFormatConstants.ExistingSingletonFormatVersion;
        internal bool IsNewer => FormatVersion > NewestSupported;

        internal InspectionFormatVersionException(ushort formatVersion) => FormatVersion = formatVersion;
    }

    internal sealed class SaveDataInspection
    {
        internal readonly struct Section
        {
            internal readonly string Kind;
            internal readonly ulong TypeKey;
            internal readonly Bytes16 SchemaHash;
            internal readonly uint Count;
            internal readonly int Length;

            internal Section(string kind, ulong typeKey, Bytes16 schemaHash, uint count, int length)
            {
                Kind = kind;
                TypeKey = typeKey;
                SchemaHash = schemaHash;
                Count = count;
                Length = length;
            }
        }

        internal ushort FormatVersion { get; private set; }
        internal ushort GameDataVersion { get; private set; }
        internal string WorldIdentity { get; private set; }
        internal Section[] Sections { get; private set; }
        internal int ExistingPersistentIds { get; private set; }
        internal int MissingPersistentIds { get; private set; }
        internal int EntitiesWithoutPersistentId { get; private set; }

        internal static SaveDataInspection Read(Func<Stream> openRead, CancellationToken cancellation = default)
        {
            using var buffers = new BufferScope();
            var gate = new CancellationGate(cancellation);
            var request = new LoadReadRequest(openRead, compressionEnabled: true);
            var bytes = ReadSaveDataStage.ReadImmediately(in request, buffers, gate, CheckFormatVersion);
            gate.ThrowIfCancellationRequested();
            var view = ParseSaveDataStage.ParseImmediately(in bytes, buffers);
            gate.ThrowIfCancellationRequested();
            var header = view.Header;
            var result = new SaveDataInspection
            {
                FormatVersion = header.FormatVersion,
                GameDataVersion = header.GameDataVersion,
                WorldIdentity = Encoding.UTF8.GetString(view.ReadBytes(header.WorldIdentityOffset, header.WorldIdentityLength).ToArray()),
                Sections = new Section[view.Sections.Length],
            };
            for (int index = 0; index < result.Sections.Length; index++)
            {
                var section = view.Sections[index];
                result.Sections[index] = new Section(((SectionKind)section.Kind).ToString(),
                    section.TypeKey, section.SchemaHash, section.Count, section.Length);
            }
            var entities = buffers.AllocateArray<ECSave.Dod.Validation.SavedEntityRecord>(view.EntityCount, NativeArrayOptions.UninitializedMemory);
            if (!view.TryReadEntities(entities))
                throw new PipelineFailureException(StoredErrorCode.BoundsExceeded);
            for (int index = 0; index < entities.Length; index++)
            {
                if ((index & 1023) == 0) gate.ThrowIfCancellationRequested();
                var entity = entities[index];
                if (!entity.Id.IsValid) result.EntitiesWithoutPersistentId++;
                else if (entity.Exists != 0) result.ExistingPersistentIds++;
                else result.MissingPersistentIds++;
            }
            return result;
        }

        private static void CheckFormatVersion(ushort version)
        {
            if (version < SaveFormatConstants.CoreFormatVersion || version > SaveFormatConstants.ExistingSingletonFormatVersion)
                throw new InspectionFormatVersionException(version);
        }
    }
}
