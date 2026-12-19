using ECSave.Application.Pipeline;

namespace ECSave.Application.Save
{
    internal static class SnapshotSize
    {
        internal static int RequireInt(long count)
        {
            if (count < 0 || count > int.MaxValue) throw new PipelineFailureException(StoredErrorCode.LimitExceeded);
            return (int)count;
        }
    }
}
