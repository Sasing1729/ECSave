using System.Threading;
using System.Threading.Tasks;
using ECSave.Dod.Store;
using ECSave.Dod.Validation;
using ECSave.Application.Diagnostics;
using ECSave.Application.Execution;
using Unity.Collections;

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
        int CountUnrecorded();
        void CompactDelta(ref SnapshotData snapshot, NativeArray<PiStateRecord>.ReadOnly piStates);
        void EncodeSection(in BaseSourceEncodeInput input, out SectionBytes section);
    }
}
