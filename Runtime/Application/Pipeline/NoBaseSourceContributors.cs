using System;
using System.Threading;
using System.Threading.Tasks;
using ECSave.Dod.Store;
using ECSave.Application.Diagnostics;
using ECSave.Application.Execution;
using Unity.Jobs;

namespace ECSave.Application.Pipeline
{
    /// <summary>Default port used when Base Source integration is not configured.</summary>
    internal sealed class NoBaseStateWaiter : IBaseStateWaiter
    {
        public ValueTask<StoredErrorCode?> WaitAsync(CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Base State waiting was requested while Base Source is disabled.");
    }

    internal sealed class NoBaseSourceSave : IBaseSourceSaveContributor
    {
        public bool IsEnabled => false;
        public int CountUnrecorded() => 0;
        public JobHandle ScheduleDelta(in SaveDeltaInput input, JobHandle dependency, out DeltaResult result)
        {
            result = default;
            return dependency;
        }
        public void EncodeSection(in BaseSourceEncodeInput input, out SectionBytes section) => section = default;
    }

    internal sealed class NoBaseSourceLoad : IBaseSourceLoadContributor
    {
        public bool IsEnabled => false;
        public SourceCheck CheckSources(in SourceCheckInput input, IDiagnosticsSink diagnostics) => default;
        public void MapDerived(in MapDerivedInput input, ref MappingTable mapping) { }
        public void PlanDelta(in PlanDeltaInput input, BufferScope buffers, ref ApplyPlan plan) { }
    }
}
