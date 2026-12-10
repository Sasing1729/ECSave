using System;
using ECSave;

namespace ECSave.Application.Pipeline
{
    /// <summary>Blocking pipeline driver for synchronous Save/Load calls.</summary>
    internal static class SyncDriver
    {
        public static TOut Drive<TIn, TOut>(IStage<TIn, TOut> pipeline, TIn input, StageServices services)
        {
            if (pipeline == null) throw new ArgumentNullException(nameof(pipeline));
            if (services == null) throw new ArgumentNullException(nameof(services));

            IStageRun<TOut> run = pipeline.Start(input, services);
            if (run == null) throw new InvalidOperationException("A pipeline stage returned a null run.");

            while (true)
            {
                services.Gate.ThrowIfCancellationRequested();
                StageWait wait = run.Poll();
                switch (wait)
                {
                    case StageWait.None:
                        return run.Output;
                    case StageWait.Jobs:
                        run.PendingJobs.Complete();
                        break;
                    case StageWait.Offload:
                        Action work = run.PendingWork;
                        if (work == null) throw new InvalidOperationException("An Offload wait requires pending work.");
                        work();
                        break;
                    case StageWait.BaseState:
                        throw new PipelineFailureException(StoredErrorCode.BaseStateMissing);
                    case StageWait.NextFrame:
                        // A synchronous caller has no frame boundary; continue polling inline.
                        break;
                    default:
                        throw new InvalidOperationException("A pipeline stage returned an unknown wait state.");
                }
            }
        }
    }
}
