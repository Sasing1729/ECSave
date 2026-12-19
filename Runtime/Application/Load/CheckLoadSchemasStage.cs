using System;
using ECSave.Application.Pipeline;
using ECSave.Application.Registry;
using ECSave.Dod.Store;
using ECSave.Dod.Validation;
using Unity.Collections;
using Unity.Jobs;

namespace ECSave.Application.Load
{
    internal enum LoadSchemaStatus : byte { Metadata, Current, Historical, Archived }

    internal readonly struct CheckedLoadSchemas
    {
        internal readonly SaveDataView Data;
        internal readonly NativeArray<LoadSchemaStatus>.ReadOnly Sections;
        internal readonly IBaseStateApplyCheck BaseStateApplyCheck;

        internal CheckedLoadSchemas(in SaveDataView data, NativeArray<LoadSchemaStatus>.ReadOnly sections,
            IBaseStateApplyCheck baseStateApplyCheck = null)
        {
            Data = data;
            Sections = sections;
            BaseStateApplyCheck = baseStateApplyCheck;
        }
    }

    internal sealed class CheckLoadSchemasStage : IStage<SaveDataView, CheckedLoadSchemas>
    {
        private readonly ushort _gameDataVersion;
        private readonly byte[] _worldIdentityUtf8;
        private readonly LockSchemaLayouts _history;

        internal CheckLoadSchemasStage(ushort gameDataVersion, byte[] worldIdentityUtf8, LockSchemaLayouts history = null)
        {
            _gameDataVersion = gameDataVersion;
            _worldIdentityUtf8 = worldIdentityUtf8;
            _history = history ?? LockSchemaLayouts.Generated;
        }

        internal static readonly Unity.Profiling.ProfilerMarker MainThreadWork = new Unity.Profiling.ProfilerMarker("ECSave.Load.CheckLoadSchemas");

        public IStageRun<CheckedLoadSchemas> Start(in SaveDataView input, StageServices services)
        {
            using var measurement = MainThreadWork.Auto();
            return new Run(this, in input, services);
        }

        private sealed class Run : IStageRun<CheckedLoadSchemas>
        {
            private readonly CheckLoadSchemasStage _stage;
            private readonly SaveDataView _data;
            private readonly StageServices _services;

            internal Run(CheckLoadSchemasStage stage, in SaveDataView data, StageServices services)
            {
                _stage = stage;
                _data = data;
                _services = services;
            }

            public JobHandle PendingJobs => default;
            public Action PendingWork => null;
            public CheckedLoadSchemas Output { get; private set; }

            public StageWait Poll()
            {
                using var measurement = MainThreadWork.Auto();
                LoadHeaderValidation.RequireCompatible(in _data, _stage._gameDataVersion, _stage._worldIdentityUtf8);
                var scope = _services.BaseStateWaiter as IBaseStateScopeCheck;
                IBaseStateApplyCheck applyCheck = null;
                if (scope != null)
                {
                    var wait = scope.Check(in _data, _services, out applyCheck);
                    if (wait != StageWait.None) return wait;
                }
                var sections = _services.Buffers.AllocateArray<LoadSchemaStatus>(_data.Sections.Length, NativeArrayOptions.UninitializedMemory);
                for (int i = 0; i < sections.Length; i++)
                    sections[i] = CheckSection(in _data, _data.Sections[i], in _services.Registry, _stage._history, scope != null);
                Output = new CheckedLoadSchemas(in _data, sections.AsReadOnly(), applyCheck);
                return StageWait.None;
            }
        }

        private static LoadSchemaStatus CheckSection(in SaveDataView data, SectionEntry section, in CompiledRegistryView registry,
            LockSchemaLayouts history, bool baseSourceEnabled)
        {
            var kind = (SectionKind)section.Kind;
            if (kind is SectionKind.EntityTable or SectionKind.SingletonBindings or SectionKind.RestoreRequirements) return LoadSchemaStatus.Metadata;
            if (kind == SectionKind.BaseSource)
            {
                if (!baseSourceEnabled) throw new PipelineFailureException(StoredErrorCode.FeatureMismatch);
                return LoadSchemaStatus.Metadata;
            }
            if (!registry.TryFindByTypeKey(section.TypeKey, out int typeIndex))
            {
                if (history.IsArchived(section.TypeKey)) return LoadSchemaStatus.Archived;
                throw new PipelineFailureException(StoredErrorCode.SchemaNotFound);
            }
            if (kind == SectionKind.FilterMatch) return LoadSchemaStatus.Metadata;

            var current = registry.Types[typeIndex];
            var expectedKind = current.Kind switch
            {
                TypeKind.Component => SectionKind.Component,
                TypeKind.Buffer => SectionKind.Buffer,
                TypeKind.SharedComponent => SectionKind.SharedComponent,
                TypeKind.ChunkComponent => SectionKind.ChunkComponent,
                _ => throw new InvalidOperationException("Invalid compiled type kind."),
            };
            if (kind != expectedKind)
                throw new PipelineFailureException(StoredErrorCode.SectionMalformed);

            bool hasRefOffsets = kind == SectionKind.Component || kind == SectionKind.Buffer;
            if (section.SchemaHash == current.SchemaHash)
            {
                if (section.ElementSize != (uint)current.ElementSize)
                    throw new PipelineFailureException(StoredErrorCode.ElementSizeMismatch);
                if (hasRefOffsets)
                {
                    if (section.RefFieldCount != current.RefCount)
                        throw new PipelineFailureException(StoredErrorCode.RefOffsetsMismatch);
                    for (int i = 0; i < current.RefCount; i++)
                        RequireRefOffset(in data, in section, i,
                            (uint)registry.Refs[current.RefStart + i].CanonicalOffset);
                }
                return LoadSchemaStatus.Current;
            }

            if (!history.TryGet(section.TypeKey, section.SchemaHash, out var previous))
                throw new PipelineFailureException(StoredErrorCode.SchemaNotFound);
            if (section.ElementSize != previous.ElementSize)
                throw new PipelineFailureException(StoredErrorCode.ElementSizeMismatch);
            if (hasRefOffsets)
            {
                var offsets = history.GetRefOffsets(in previous);
                if (section.RefFieldCount != offsets.Length)
                    throw new PipelineFailureException(StoredErrorCode.RefOffsetsMismatch);
                for (int i = 0; i < offsets.Length; i++)
                    RequireRefOffset(in data, in section, i, offsets[i]);
            }
            return LoadSchemaStatus.Historical;
        }

        private static void RequireRefOffset(in SaveDataView data, in SectionEntry section, int index, uint expected)
        {
            if (data.GetReferenceOffset(in section, index) != expected)
                throw new PipelineFailureException(StoredErrorCode.RefOffsetsMismatch);
        }
    }
}
