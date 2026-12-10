using System;
using System.Collections.Generic;
using ECSave.Application.Diagnostics;
using ECSave.Codec.Format;
using ECSave.Dod.Store;
using ECSave.Dod.Validation;
using ECSave.Model;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;

namespace ECSave.Application.BaseSource
{
    internal static unsafe class BaseSourceCompatibility
    {
        internal static bool Validate(in SaveDataView data, BaseSourceSettings settings,
            IReadOnlyDictionary<BaseStateSectionKey, RecordedBaseState> available,
            Func<BaseStateSectionKey, RecordedBaseState, Bytes16?> getSectionHash, IDiagnosticsSink diagnostics)
        {
            if (available == null || (settings.Validation != SubSceneValidation.Strict && !settings.ValidateRestoreMode))
                return true;

            byte* bytes = (byte*)data.Bytes.GetUnsafeReadOnlyPtr();
            foreach (var section in data.Sections)
            {
                if (section.Kind != (ushort)SectionKind.BaseSource) continue;
                bool instanceScoped = section.InstanceScopedSubScenes;
                uint first = 0;
                for (int index = 0; index < section.SubSceneCount; index++)
                {
                    uint end = CanonicalFormat.ReadU32(bytes + section.LoadedSectionEndsOffset + index * sizeof(uint));
                    byte* row = BaseSourceFormat.SceneRow(bytes, section.SubScenesOffset, index, instanceScoped);
                    int stateOffset = BaseSourceFormat.StateOffset(instanceScoped);
                    var guid = new Bytes16(CanonicalFormat.ReadU64(row), CanonicalFormat.ReadU64(row + sizeof(ulong)));
                    ulong instance = BaseSourceFormat.SceneInstanceKey(row, instanceScoped);
                    if (first != end && available.ContainsKey(KeyAt(bytes, in section, guid, instance, first)))
                    {
                        var name = BaseStateStreamingObserver.ToRuntimeGuid(guid).ToString();
                        if (settings.ValidateRestoreMode)
                        {
                            var currentMode = settings.RestoreModes.TryGetValue(Guid.ParseExact(name, "N"), out var declared)
                                ? declared : RestoreMode.Required;
                            if (row[stateOffset + 1] != (byte)currentMode)
                                return Fail(diagnostics, name, instance, "The saved RestoreMode differs from the current declaration.");
                        }
                        if (settings.Validation == SubSceneValidation.Strict)
                        {
                            using var hashes = new NativeArray<BaseStateSectionHash>((int)(end - first), Allocator.Temp);
                            var output = hashes;
                            for (uint item = first; item < end; item++)
                            {
                                var key = KeyAt(bytes, in section, guid, instance, item);
                                if (!available.TryGetValue(key, out var snapshot) ||
                                    getSectionHash?.Invoke(key, snapshot) is not Bytes16 hash)
                                    return Fail(diagnostics, name, instance, "The current Base State cannot be hashed.");
                                output[(int)(item - first)] = new BaseStateSectionHash { Section = key.Section, Hash = hash };
                            }

                            var saved = new Bytes16(CanonicalFormat.ReadU64(row + stateOffset + 2),
                                CanonicalFormat.ReadU64(row + stateOffset + 10));
                            if (!BaseStateContentHash.TryCombineSections(hashes, out var actual) || actual != saved)
                                return Fail(diagnostics, name, instance, "The saved ContentHash differs from the current Base State.");
                        }
                    }
                    first = end;
                }
                break;
            }
            return true;
        }

        private static BaseStateSectionKey KeyAt(byte* bytes, in SectionEntry section, Bytes16 guid, ulong instance, uint index) =>
            new BaseStateSectionKey(guid,
                (int)CanonicalFormat.ReadU32(bytes + section.LoadedSectionIndicesOffset + (long)index * sizeof(uint)), instance);

        private static bool Fail(IDiagnosticsSink diagnostics, string scene, ulong instance, string message)
        {
            diagnostics.AddDiagnostic(new DiagnosticItem(DiagnosticCode.Other, message, null,
                DiagnosticTarget.ForSection($"{scene} / instance {instance}")));
            return false;
        }
    }
}
