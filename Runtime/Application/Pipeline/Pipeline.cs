using System;

namespace ECSave.Application.Pipeline
{
    /// <summary>Builds a statically typed, sequential pipeline of stages.</summary>
    internal static class Pipeline
    {
        public static PipelineBuilder<TIn, TOut> Begin<TIn, TOut>(IStage<TIn, TOut> first)
        {
            if (first == null) throw new ArgumentNullException(nameof(first));
            return new PipelineBuilder<TIn, TOut>(first);
        }
    }

    internal sealed class PipelineBuilder<TIn, TOut> : IStage<TIn, TOut>
    {
        private readonly IStage<TIn, TOut> _stage;

        internal PipelineBuilder(IStage<TIn, TOut> stage) { _stage = stage; }

        public PipelineBuilder<TIn, TNext> Then<TNext>(IStage<TOut, TNext> next)
        {
            if (next == null) throw new ArgumentNullException(nameof(next));
            return new PipelineBuilder<TIn, TNext>(new ChainedStage<TIn, TOut, TNext>(_stage, next));
        }

        public IStageRun<TOut> Start(in TIn input, StageServices services) => _stage.Start(input, services);
    }

    internal sealed class ChainedStage<TIn, TMid, TOut> : IStage<TIn, TOut>
    {
        private readonly IStage<TIn, TMid> _first;
        private readonly IStage<TMid, TOut> _second;

        public ChainedStage(IStage<TIn, TMid> first, IStage<TMid, TOut> second)
        {
            _first = first;
            _second = second;
        }

        public IStageRun<TOut> Start(in TIn input, StageServices services) =>
            new ChainedRun<TIn, TMid, TOut>(_first.Start(input, services), _second, services);
    }

    internal sealed class ChainedRun<TIn, TMid, TOut> : IStageRun<TOut>
    {
        private readonly IStageRun<TMid> _firstRun;
        private readonly IStage<TMid, TOut> _secondStage;
        private readonly StageServices _services;
        private IStageRun<TOut> _secondRun;
        private bool _completed;

        public ChainedRun(IStageRun<TMid> firstRun, IStage<TMid, TOut> secondStage, StageServices services)
        {
            _firstRun = firstRun ?? throw new ArgumentNullException(nameof(firstRun));
            _secondStage = secondStage;
            _services = services;
        }

        private bool IsFirstActive => _secondRun == null;

        public StageWait Poll()
        {
            if (_completed) return StageWait.None;

            while (true)
            {
                if (IsFirstActive)
                {
                    StageWait firstWait = _firstRun.Poll();
                    if (firstWait != StageWait.None) return firstWait;
                    TMid middle = _firstRun.Output;
                    _secondRun = _secondStage.Start(middle, _services) ??
                        throw new InvalidOperationException("A pipeline stage returned a null run.");
                    if (AsyncDriver.ShouldYieldForFrameDeadline()) return StageWait.NextFrame;
                    continue;
                }
                StageWait wait = _secondRun.Poll();
                _completed = wait == StageWait.None;
                return wait;
            }
        }

        public Unity.Jobs.JobHandle PendingJobs => IsFirstActive ? _firstRun.PendingJobs : _secondRun.PendingJobs;
        public Action PendingWork => IsFirstActive ? _firstRun.PendingWork : _secondRun.PendingWork;
        public TOut Output => _completed
            ? _secondRun.Output
            : throw new InvalidOperationException("Pipeline output is not available until all stages complete.");
    }
}
