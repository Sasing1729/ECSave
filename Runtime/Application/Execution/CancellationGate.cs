using System.Threading;

namespace ECSave.Application.Execution
{
    /// <summary>One-way boundary after which cancellation requests are ignored.</summary>
    internal sealed class CancellationGate
    {
        private int _closed;

        internal CancellationGate(CancellationToken token = default) => Token = token;

        internal CancellationToken Token { get; }
        public bool IsClosed => Volatile.Read(ref _closed) != 0;
        internal bool IsCancellationRequested => !IsClosed && Token.IsCancellationRequested;

        internal void ThrowIfCancellationRequested()
        {
            if (!IsClosed) Token.ThrowIfCancellationRequested();
        }

        internal bool TryClose()
        {
            if (IsCancellationRequested) return false;
            Interlocked.Exchange(ref _closed, 1);
            return true;
        }
    }
}
