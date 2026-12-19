using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using ECSave.Application.Diagnostics;
using ECSave.Application.Execution;
using ECSave.Application.Pipeline;
using ECSave.Application.Registry;
using ECSave.Codec.Format;
using ECSave.Dod.Store;
using ECSave.Dod.Validation;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;

namespace ECSave.Application.Load
{
    internal static unsafe class LegacySingletonMigration
    {
        internal static SingletonConditionApproval InspectConditionChange(Func<Stream> openRead, SaveScope scope,
            ulong typeKey, out string[] typeNames)
        {
            using var buffers = new BufferScope();
            var request = new LoadReadRequest(openRead, compressionEnabled: true);
            var raw = ReadSaveDataStage.ReadImmediately(in request, buffers, new CancellationGate(default));
            var data = ParseSaveDataStage.ParseImmediately(in raw, buffers);
            if (data.Header.FormatVersion < SaveFormatConstants.ExistingSingletonFormatVersion)
                throw new InvalidOperationException("Choose a version 4 or later save to approve a restore condition change.");
            var definition = scope.Build();
            if (data.Header.GameDataVersion > definition.GameDataVersion)
                throw new InvalidOperationException("The save uses a newer game data version than this SaveScope.");
            using var compiled = CompiledRegistryBuilder.Build(definition);
            var registry = compiled.View;
            Type type = scope.GetType();
            string scopeKey = type.Assembly.GetName().Name + ":" + type.FullName;
            foreach (var group in LoadSingletonBindings.Read(in data))
                if (group.IncludesType(typeKey))
                    return group.DescribeConditionChange(in registry, scopeKey, out typeNames);
            throw new InvalidOperationException("This save has no singleton group for the selected component.");
        }

        internal static List<int> Inspect(Func<Stream> openRead, ulong typeKey, out ushort version,
            out string worldIdentity, out string fingerprint)
        {
            using var buffers = new BufferScope();
            var input = new LoadReadRequest(openRead, compressionEnabled: true);
            var raw = ReadSaveDataStage.ReadImmediately(in input, buffers, new CancellationGate(default));
            var data = ParseSaveDataStage.ParseImmediately(in raw, buffers);
            var header = data.Header;
            if (header.FormatVersion >= SaveFormatConstants.ExistingSingletonFormatVersion)
                throw new InvalidOperationException("Choose a save written before singleton bindings were introduced.");
            foreach (var section in data.Sections)
            {
                if (section.Kind != (ushort)SectionKind.Component || section.TypeKey != typeKey || section.Count == 0) continue;
                byte* pointer = (byte*)data.SectionBytes.GetUnsafeReadOnlyPtr();
                var rows = new List<int>(checked((int)section.Count));
                for (int i = 0; i < section.Count; i++)
                    rows.Add(checked((int)CanonicalFormat.ReadU32(pointer + section.EntityIndicesOffset + i * sizeof(uint))));
                version = header.GameDataVersion;
                worldIdentity = Encoding.UTF8.GetString(data.ReadBytes(header.WorldIdentityOffset, header.WorldIdentityLength).ToArray());
                fingerprint = Fingerprint(data.SectionBytes);
                return rows;
            }
            throw new InvalidOperationException("This file does not contain saved values for the selected component.");
        }

        internal static LoadSingletonBindings[] Plan(in SaveDataView data, in CompiledRegistryView registry,
            NativeArray<SavedEntityRecord>.ReadOnly rows, IReadOnlyList<LegacySingletonApproval> approvals,
            string scope, IDiagnosticsSink diagnostics, out Dictionary<ulong, int> selectedRows)
        {
            selectedRows = null;
            if (string.IsNullOrEmpty(scope) || approvals.Count == 0) return Array.Empty<LoadSingletonBindings>();

            var groups = new SortedDictionary<int, List<ulong>>();
            string world = null;
            string fingerprint = null;
            byte* bytes = (byte*)data.SectionBytes.GetUnsafeReadOnlyPtr();
            foreach (var section in data.Sections)
            {
                if (section.Kind != (ushort)SectionKind.Component || section.Count == 0 ||
                    !registry.TryFindByTypeKey(section.TypeKey, out int typeIndex)) continue;
                var type = registry.Types[typeIndex];
                if (!type.RestoreToExistingSingleton) continue;

                int? selected = null;
                foreach (var approval in approvals)
                {
                    if (approval.Scope != scope || approval.TypeKey != section.TypeKey ||
                        approval.GameDataVersion != data.Header.GameDataVersion ||
                        approval.ConditionSignature != type.SingletonConditionSignature) continue;
                    if (approval.WorldIdentity != null)
                    {
                        world ??= Encoding.UTF8.GetString(data.ReadBytes(data.Header.WorldIdentityOffset,
                            data.Header.WorldIdentityLength).ToArray());
                        if (world != approval.WorldIdentity) continue;
                    }
                    if (approval.FrameSha256 != null)
                    {
                        fingerprint ??= Fingerprint(data.SectionBytes);
                        if (!string.Equals(fingerprint, approval.FrameSha256, StringComparison.OrdinalIgnoreCase)) continue;
                    }
                    if (approval.EntityIndex.HasValue && approval.FrameSha256 == null) continue;
                    int index = FindRow(bytes, in section, approval.EntityIndex);
                    if (index < 0 || (uint)index >= (uint)rows.Length || rows[index].Exists == 0) continue;
                    if (selected.HasValue && selected != index)
                    {
                        diagnostics.AddDiagnostic(new DiagnosticItem(DiagnosticCode.InvalidMapping,
                            "Legacy singleton approvals select different rows.", "Resolve the conflicting file approvals in Save Schema.",
                            DiagnosticTarget.ForSection("SingletonBindings")));
                        throw new PipelineFailureException(StoredErrorCode.MappingInvalid);
                    }
                    selected = index;
                }
                if (!selected.HasValue) continue;
                if (!groups.TryGetValue(selected.Value, out var keys))
                {
                    keys = new List<ulong>();
                    groups.Add(selected.Value, keys);
                }
                keys.Add(section.TypeKey);
                if (section.Count > 1)
                {
                    selectedRows ??= new Dictionary<ulong, int>();
                    selectedRows.Add(section.TypeKey, selected.Value);
                }
            }

            var result = new LoadSingletonBindings[groups.Count];
            int groupIndex = 0;
            foreach (var group in groups)
            {
                if (!SingletonRestoreSignature.TryForGroup(group.Value, in registry, out var signature))
                    throw new PipelineFailureException(StoredErrorCode.MappingInvalid);
                result[groupIndex++] = new LoadSingletonBindings(group.Key, group.Value.ToArray(), signature);
            }
            return result;
        }

        private static int FindRow(byte* bytes, in SectionEntry section, int? entityIndex)
        {
            if (!entityIndex.HasValue)
                return section.Count == 1 ? checked((int)CanonicalFormat.ReadU32(bytes + section.EntityIndicesOffset)) : -1;
            for (int row = 0; row < section.Count; row++)
            {
                uint index = CanonicalFormat.ReadU32(bytes + section.EntityIndicesOffset + row * sizeof(uint));
                if (index == entityIndex.Value) return entityIndex.Value;
            }
            return -1;
        }

        internal static string Fingerprint(NativeArray<byte> frame)
        {
            using var sha = SHA256.Create();
            var buffer = new byte[Math.Min(frame.Length, 65536)];
            for (int offset = 0; offset < frame.Length;)
            {
                int size = Math.Min(buffer.Length, frame.Length - offset);
                NativeArray<byte>.Copy(frame, offset, buffer, 0, size);
                sha.TransformBlock(buffer, 0, size, buffer, 0);
                offset += size;
            }
            sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            return BitConverter.ToString(sha.Hash).Replace("-", "");
        }
    }
}
