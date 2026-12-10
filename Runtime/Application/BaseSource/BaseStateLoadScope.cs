using System;
using System.Collections.Generic;
using System.Buffers.Binary;
using ECSave.Application.Diagnostics;
using ECSave.Application.Execution;
using ECSave.Application.Pipeline;
using ECSave.Codec.Format;
using ECSave.Dod.Store;
using ECSave.Dod.Validation;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;

namespace ECSave.Application.BaseSource
{
    internal enum BaseStateScopeStatus : byte { Available, Pending, Unresolved, UnsupportedFormat, InitialStateUnavailable }

    internal enum SectionLoadFailure : byte { None, Missing, Failed, InitialStateUnavailable }

    internal static unsafe class BaseStateLoadScope
    {
        internal static bool TryResolveMember(in SavedDeltaLocation location, in SavedEntityRecord entity,
            IReadOnlyDictionary<BaseStateSectionKey, RecordedBaseState> snapshots,
            out RecordedBaseState baseline, out Entity target, out bool skipped)
        {
            baseline = default;
            target = Entity.Null;
            skipped = false;
            if (location.SourceKind != 0 || location.Section > int.MaxValue ||
                entity.Id != BaseSourceIdentity.SubSceneMember(location.Source, location.InstanceKey, location.MemberKey))
                return false;
            var key = new BaseStateSectionKey(location.Source, (int)location.Section, location.InstanceKey);
            if (!snapshots.TryGetValue(key, out baseline))
            {
                skipped = true;
                return true;
            }
            foreach (var member in baseline.Members)
            {
                if (member.Key != location.MemberKey) continue;
                target = member.Entity;
                return true;
            }
            return entity.Exists == 0;
        }

        internal static BaseStateScopeStatus Prepare(in SaveDataView data, BaseStateRecorder recorder, BufferScope loadBuffers,
            IDiagnosticsSink diagnostics,
            out IBaseStateApplyCheck applyCheck, out IReadOnlyDictionary<BaseStateSectionKey, RecordedBaseState> snapshots,
            out IReadOnlyList<BaseStateSectionKey> pendingRequiredSections,
            Func<BaseStateSectionKey, SectionLoadFailure> getLoadFailure = null)
        {
            applyCheck = null;
            snapshots = null;
            pendingRequiredSections = Array.Empty<BaseStateSectionKey>();
            foreach (var section in data.Sections)
            {
                if (section.Kind != (ushort)SectionKind.BaseSource) continue;
                if (section.LoadedSectionEndsOffset < 0) return BaseStateScopeStatus.UnsupportedFormat;

                var keys = new List<BaseStateSectionKey>();
                var skipped = new List<WarningItem>();
                var required = new List<BaseStateSectionKey>();
                byte* bytes = (byte*)data.SectionBytes.GetUnsafeReadOnlyPtr();
                uint start = 0;
                for (int scene = 0; scene < section.SubSceneCount; scene++)
                {
                    uint end = CanonicalFormat.ReadU32(bytes + section.LoadedSectionEndsOffset + scene * sizeof(uint));
                    bool instanceScoped = section.InstanceScopedSubScenes;
                    byte* row = BaseSourceFormat.SceneRow(bytes, section.SubScenesOffset, scene, instanceScoped);
                    var guid = new Bytes16(CanonicalFormat.ReadU64(row), CanonicalFormat.ReadU64(row + sizeof(ulong)));
                    ulong instanceKey = BaseSourceFormat.SceneInstanceKey(row, instanceScoped);
                    int firstKey = keys.Count;
                    bool sceneWaiting = false;
                    bool isRequired = row[BaseSourceFormat.StateOffset(instanceScoped) + 1] == (byte)RestoreMode.Required;
                    for (uint index = start; index < end; index++)
                    {
                        uint number = CanonicalFormat.ReadU32(bytes + section.LoadedSectionIndicesOffset + (long)index * sizeof(uint));
                        var key = new BaseStateSectionKey(guid, (int)number, instanceKey);
                        var failure = recorder.GetStreamingFailure(key);
                        if (failure == SectionLoadFailure.None)
                            failure = getLoadFailure?.Invoke(key) ?? SectionLoadFailure.None;
                        if (failure != SectionLoadFailure.None)
                        {
                            string target = FormatScene(guid) + $" / instance {instanceKey} / section {number}";
                            bool initialStateUnavailable = failure == SectionLoadFailure.InitialStateUnavailable;
                            string message = failure switch
                            {
                                SectionLoadFailure.Missing => "The saved SubScene section is missing.",
                                SectionLoadFailure.InitialStateUnavailable => "The initial Base State of the SubScene section is unavailable.",
                                _ => "The saved SubScene section failed to load.",
                            };
                            if (isRequired)
                            {
                                var code = initialStateUnavailable ? DiagnosticCode.Other : DiagnosticCode.BaseSourceUnresolved;
                                diagnostics.AddDiagnostic(new DiagnosticItem(code, message,
                                    "Check the SubScene content and streaming request.", DiagnosticTarget.ForSection(target)));
                                return initialStateUnavailable ? BaseStateScopeStatus.InitialStateUnavailable : BaseStateScopeStatus.Unresolved;
                            }
                            skipped.Add(new WarningItem(WarningCode.OptionalSubSceneSkipped, WarningSeverity.Info,
                                message, target, "Check the SubScene content and streaming request."));
                            keys.RemoveRange(firstKey, keys.Count - firstKey);
                            sceneWaiting = false;
                            break;
                        }
                        if (!recorder.IsReady(key))
                        {
                            sceneWaiting = true;
                            if (isRequired) required.Add(key);
                        }
                        keys.Add(key);
                    }
                    if (sceneWaiting && !isRequired)
                    {
                        skipped.Add(new WarningItem(WarningCode.OptionalSubSceneSkipped, WarningSeverity.Info,
                            "The saved SubScene scope is waiting for Base State.", FormatScene(guid),
                            "Load the SubScene before restoring it."));
                        keys.RemoveRange(firstKey, keys.Count - firstKey);
                    }
                    start = end;
                }
                if (required.Count != 0)
                {
                    pendingRequiredSections = required;
                    return BaseStateScopeStatus.Pending;
                }
                if (!recorder.TryObserveLoad(keys, out var check)) return BaseStateScopeStatus.Pending;
                var captured = new Dictionary<BaseStateSectionKey, RecordedBaseState>(keys.Count);
                var copies = new BufferScope();
                try
                {
                    foreach (var key in keys)
                    {
                        if (!recorder.TryGet(key, out var record)) return BaseStateScopeStatus.Pending;
                        captured.Add(key, record.CopyTo(copies));
                    }
                    loadBuffers.Own(copies);
                    copies = null;
                    applyCheck = check;
                    snapshots = captured;
                    foreach (var warning in skipped) diagnostics.AddWarning(in warning);
                    return BaseStateScopeStatus.Available;
                }
                finally { copies?.Dispose(); }
            }
            return BaseStateScopeStatus.Available;
        }

        private static string FormatScene(Bytes16 guid) =>
            $"{BinaryPrimitives.ReverseEndianness(guid.Low):x16}{BinaryPrimitives.ReverseEndianness(guid.High):x16}";
    }
}
