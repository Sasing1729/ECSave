using System.Threading;
using System.Threading.Tasks;
using ECSave.Dod.Store;
using ECSave.Dod.Validation;
using ECSave.Application.Diagnostics;
using ECSave.Application.Execution;
using Unity.Collections;
using Unity.Jobs;

namespace ECSave.Application.Pipeline
{
    internal interface IBaseStateWaiter
    {
        ValueTask<StoredErrorCode?> WaitAsync(CancellationToken cancellationToken);
    }

    internal interface IBaseStateScopeCheck
    {
        StageWait Check(in SaveDataView data, StageServices services, out IBaseStateApplyCheck applyCheck);
    }

    internal interface IBaseStateApplyCheck
    {
        bool IsCurrent(IDiagnosticsSink diagnostics);
    }

    internal interface IBaseSourceSaveContributor
    {
        bool IsEnabled { get; }
        int CountUnrecorded();
        JobHandle ScheduleDelta(in SaveDeltaInput input, JobHandle dependency, out DeltaResult result);
        void EncodeSection(in BaseSourceEncodeInput input, out SectionBytes section);
    }

    internal interface IBaseSourceLoadContributor
    {
        bool IsEnabled { get; }
        SourceCheck CheckSources(in SourceCheckInput input, IDiagnosticsSink diagnostics);
        void MapDerived(in MapDerivedInput input, ref MappingTable mapping);
        void PlanDelta(in PlanDeltaInput input, BufferScope buffers, ref ApplyPlan plan);
    }
}
