using System;
using Unity.Jobs;
using ECSave.Dod.Store;
using ECSave.Application.Diagnostics;
using ECSave.Application.Execution;

namespace ECSave.Application.Pipeline
{
    internal enum StageWait : byte { None = 0, Jobs = 1, BaseState = 2, NextFrame = 3, Offload = 4 }

    internal interface IStage<TIn, TOut>
    {
        IStageRun<TOut> Start(in TIn input, StageServices services);
    }

    internal interface IStageRun<TOut>
    {
        /// <summary>Advances the stage and returns <see cref="StageWait.None"/> when it has completed.</summary>
        StageWait Poll();
        JobHandle PendingJobs { get; }
        Action PendingWork { get; }

        /// <summary>Gets the completed stage output.</summary>
        /// <remarks>Only read after <see cref="Poll"/> returns <see cref="StageWait.None"/>.</remarks>
        TOut Output { get; }
    }

    /// <summary>Shared read-only services for one pipeline operation.</summary>
    internal sealed class StageServices
    {
        public readonly CompiledRegistryView Registry;
        public readonly ExecutionOptions Options;
        public readonly BufferScope Buffers;
        private readonly DiagnosticsCollector _diagnostics;
        public IDiagnosticsSink Diagnostics => _diagnostics;
        public readonly CancellationGate Gate;
        internal bool RequiresFullRestore;
        internal bool RestrictedRestoreRegion;
        public readonly IBaseStateWaiter BaseStateWaiter;
        public readonly IBaseSourceSaveContributor BaseSourceSave;

        public StageServices(in CompiledRegistryView registry, ExecutionOptions options,
            BufferScope buffers, DiagnosticsCollector diagnostics, CancellationGate gate,
            IBaseStateWaiter baseStateWaiter = null, IBaseSourceSaveContributor baseSourceSave = null)
        {
            Registry = registry;
            Options = options;
            Buffers = buffers ?? throw new ArgumentNullException(nameof(buffers));
            _diagnostics = diagnostics ?? throw new ArgumentNullException(nameof(diagnostics));
            Gate = gate ?? throw new ArgumentNullException(nameof(gate));
            BaseStateWaiter = baseStateWaiter;
            BaseSourceSave = baseSourceSave;
        }

        internal WarningItem[] GetWarnings() => _diagnostics.GetWarnings();
        internal DiagnosticItem[] GetDiagnostics() => _diagnostics.GetDiagnostics();
    }
}
