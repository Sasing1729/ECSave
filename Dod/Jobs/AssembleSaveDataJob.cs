using ECSave.Codec.Format;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;

namespace ECSave.Dod.Jobs
{
    internal struct SaveSectionRange
    {
        public SectionKind Kind;
        public int Offset;
        public int Length;
        public bool InstanceScopedSubScenes;
    }

    [BurstCompile]
    internal unsafe struct AssembleSaveDataJob : IJob
    {
        public ushort GameDataVersion;
        [ReadOnly] public NativeArray<byte> WorldIdentity;
        [ReadOnly] public NativeArray<SaveSectionRange> Sections;
        [ReadOnly] public NativeArray<byte> Payloads;
        public NativeArray<byte> Output;
        public NativeArray<byte> ChecksumScratch;
        [WriteOnly] public NativeArray<StoredErrorCode> Error;

        public void Execute()
        {
            var output = (byte*)Output.GetUnsafePtr();
            var payloads = (byte*)Payloads.GetUnsafeReadOnlyPtr();
            int checksumOffset = SaveDataFrameFormat.ChecksumOffset(WorldIdentity.Length);
            int cursor = SaveDataFrameFormat.SectionsOffset(WorldIdentity.Length);
            ushort formatVersion = SaveFormatConstants.CoreFormatVersion;
            SectionKind previousKind = 0;
            ulong previousTypeKey = 0;
            for (int index = 0; index < Sections.Length; index++)
            {
                var section = Sections[index];
                if (section.Kind < SectionKind.EntityTable || section.Kind > SectionKind.RestoreRequirements ||
                    section.Kind < previousKind || (index == 0) != (section.Kind == SectionKind.EntityTable) ||
                    (section.Kind == SectionKind.BaseSource && previousKind == SectionKind.BaseSource))
                {
                    Error[0] = StoredErrorCode.SectionMalformed;
                    return;
                }

                var source = payloads + section.Offset;
                if (section.Kind == SectionKind.RestoreRequirements)
                {
                    if (previousKind == SectionKind.RestoreRequirements || section.Length != 1 ||
                        source[0] != SaveFormatConstants.RequireFullRestore ||
                        formatVersion == SaveFormatConstants.SectionScopedBaseSourceVersion)
                    {
                        Error[0] = StoredErrorCode.SectionMalformed;
                        return;
                    }
                    formatVersion = SaveFormatConstants.FullRestoreFormatVersion;
                }
                if (section.Kind == SectionKind.SingletonBindings)
                {
                    if (previousKind == SectionKind.SingletonBindings ||
                        formatVersion == SaveFormatConstants.SectionScopedBaseSourceVersion ||
                        !SingletonBindingsFormat.TryReadHeader(source, section.Length, out _))
                    {
                        Error[0] = StoredErrorCode.SectionMalformed;
                        return;
                    }
                    formatVersion = SaveFormatConstants.ExistingSingletonFormatVersion;
                }
                if (section.Kind == SectionKind.BaseSource)
                    formatVersion = section.InstanceScopedSubScenes
                        ? SaveFormatConstants.InstanceScopedBaseSourceVersion
                        : SaveFormatConstants.SectionScopedBaseSourceVersion;
                if (section.Kind != SectionKind.EntityTable && section.Kind != SectionKind.BaseSource &&
                    section.Kind != SectionKind.SingletonBindings && section.Kind != SectionKind.RestoreRequirements)
                {
                    ulong typeKey = section.Length < sizeof(ulong) ? 0 : CanonicalFormat.ReadU64(source);
                    if (typeKey == 0 || (section.Kind == previousKind && typeKey <= previousTypeKey))
                    {
                        Error[0] = StoredErrorCode.SectionMalformed;
                        return;
                    }
                    previousTypeKey = typeKey;
                }

                SaveDataFrameFormat.WriteSectionFrame(output + cursor, section.Kind, (uint)section.Length);
                cursor += SaveFormatConstants.SectionFrameSize;
                if (section.Length != 0) UnsafeUtility.MemCpy(output + cursor, source, section.Length);
                cursor += section.Length;
                previousKind = section.Kind;
            }

            SaveDataFrameFormat.WriteHeader(output, formatVersion, GameDataVersion, (byte*)WorldIdentity.GetUnsafeReadOnlyPtr(),
                (ushort)WorldIdentity.Length, (ushort)Sections.Length);
            if (!Checksum.TryCompute(new Xxh3Hasher(), output, Output.Length, checksumOffset,
                (byte*)ChecksumScratch.GetUnsafePtr(), out uint checksum))
            {
                Error[0] = StoredErrorCode.LimitExceeded;
                return;
            }
            CanonicalFormat.WriteU32(output + checksumOffset, checksum);
            Error[0] = default;
        }
    }
}
