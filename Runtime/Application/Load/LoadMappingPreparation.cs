using ECSave.Application.Execution;
using ECSave.Application.Registry;
using ECSave.Dod.Jobs;
using ECSave.Dod.Validation;
using Unity.Collections;
using Unity.Jobs;

namespace ECSave.Application.Load
{
    internal sealed class LoadMappingPreparation
    {
        private const int MaxInlineSections = 32;
        private readonly LoadStartSnapshot _snapshot;
        private readonly bool _automatic;
        private IndexLoadRegionJob? _regionIndex;
        private AutomaticMappingSnapshot _candidate;
        private NativeArray<StoredErrorCode> _validationError;
        private bool _indexChecked;

        internal LoadMappingPreparation(LoadStartSnapshot snapshot, bool automatic)
        {
            _snapshot = snapshot;
            _automatic = automatic;
        }

        internal void Prepare(in PendingEntityTable table, BufferScope buffers)
        {
            _regionIndex = _snapshot.PrepareRegionIndex();
            if (!_regionIndex.HasValue) return;
            _snapshot.AutoBindings.IndexRecords(retainForApply: true);
            if (!_automatic || table.Rows.Length <= LoadMappingValidation.AutomaticMapping.MaximumRowsPerBatch) return;
            _validationError = table.Error;
            _indexChecked = false;
            _candidate = AutomaticMappingSnapshot.PrepareDenseCandidate(table.Rows, _snapshot, buffers);
        }

        internal bool NeedsRegionJob => _regionIndex.HasValue;

        internal JobHandle Schedule(JobHandle validation, JobHandle entityTable = default)
        {
            if (!(_regionIndex is IndexLoadRegionJob index)) return validation;
            JobHandle indexing = default;
            try
            {
                using var timing = LoadStartSnapshot.RegionIndexWork.Auto();
                indexing = new IndexLoadRegionBatchJob
                {
                    Region = index.Region,
                    Index = index.Index.AsParallelWriter(),
                }.ScheduleBatch(index.Region.Length, 2048);
                var tableReady = entityTable.Equals(default) ? validation : entityTable;
                var denseReady = JobHandle.CombineDependencies(tableReady, indexing);
                var indexed = _candidate?.ScheduleIndex(_validationError, denseReady) ?? denseReady;
                return entityTable.Equals(default) ? indexed : JobHandle.CombineDependencies(validation, indexed);
            }
            catch
            {
                try { indexing.Complete(); }
                finally { validation.Complete(); }
                throw;
            }
        }

        internal bool CanPrepareInline(in SaveDataView data, bool hasBaseStateCheck, LockSchemaLayouts history) =>
            !_snapshot.HasPendingRegistrationIndex && !hasBaseStateCheck && data.Sections.Length <= MaxInlineSections &&
            data.Header.FormatVersion < SaveFormatConstants.ExistingSingletonFormatVersion &&
            history.LegacySingletonApprovals.Length == 0 && HasMatchingIndex();

        private bool HasMatchingIndex()
        {
            if (_candidate == null) return false;
            if (!_indexChecked && !_candidate.FinishIndex())
            {
                _candidate = null;
                return false;
            }
            _indexChecked = true;
            return true;
        }

        internal AutomaticMappingSnapshot TakeCandidate()
        {
            if (!HasMatchingIndex()) return null;
            var candidate = _candidate;
            _candidate = null;
            return candidate;
        }

        internal void DiscardCandidate()
        {
            _candidate?.Discard();
            _candidate = null;
        }
    }
}
