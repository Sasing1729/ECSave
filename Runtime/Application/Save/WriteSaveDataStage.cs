using System;
using System.Buffers;
using System.IO;
using ECSave.Application.Execution;
using ECSave.Application.Pipeline;
using Unity.Collections;
using Unity.Jobs;

namespace ECSave.Application.Save
{
    internal sealed class SaveStorageWriteException : IOException
    {
        internal SaveStorageWriteException(Exception inner) : base("Could not write SaveData to storage.", inner) { }
    }

    internal sealed class WriteSaveDataStage : IStage<PreparedSaveBytes, PreparedSaveBytes>
    {
        private readonly ISaveStorage _storage;

        internal WriteSaveDataStage(ISaveStorage storage)
        {
            _storage = storage ?? throw new ArgumentNullException(nameof(storage));
        }

        public IStageRun<PreparedSaveBytes> Start(in PreparedSaveBytes input, StageServices services) =>
            new Run(_storage, input, services.Gate);

        private sealed class Run : IStageRun<PreparedSaveBytes>
        {
            private const int CopyBufferSize = 64 * 1024;
            private readonly ISaveStorage _storage;
            private readonly PreparedSaveBytes _input;
            private readonly CancellationGate _gate;
            private bool _requested;

            internal Run(ISaveStorage storage, PreparedSaveBytes input, CancellationGate gate)
            {
                _storage = storage;
                _input = input;
                _gate = gate;
                PendingWork = Write;
            }

            public JobHandle PendingJobs => default;
            public Action PendingWork { get; }
            public PreparedSaveBytes Output { get; private set; }

            public StageWait Poll()
            {
                if (_requested) return StageWait.None;
                _requested = true;
                return StageWait.Offload;
            }

            private void Write()
            {
                _gate.ThrowIfCancellationRequested();
                Stream stream;
                try { stream = _storage.OpenWrite() ?? throw new InvalidOperationException("OpenWrite returned no stream."); }
                catch (Exception error) { throw new SaveStorageWriteException(error); }

                bool commitStarted = false;
                try
                {
                    WriteBytes(stream);
                    _gate.ThrowIfCancellationRequested();
                    InvokeStorage(stream.Flush);
                    if (!_gate.TryClose()) throw new OperationCanceledException(_gate.Token);
                    commitStarted = true;
                    InvokeStorage(() => _storage.CommitWrite(stream));
                    Output = _input;
                }
                finally
                {
                    if (!commitStarted)
                        try { _storage.AbortWrite(stream); }
                        catch { }
                    try { stream.Dispose(); }
                    catch { }
                }
            }

            private void WriteBytes(Stream stream)
            {
                byte[] copy = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
                try
                {
                    int length = _input.Bytes.Length;
                    for (int offset = 0; offset < length;)
                    {
                        _gate.ThrowIfCancellationRequested();
                        int count = Math.Min(length - offset, CopyBufferSize);
                        NativeArray<byte>.Copy(_input.Bytes, offset, copy, 0, count);
                        try { stream.Write(copy, 0, count); }
                        catch (Exception error) { throw new SaveStorageWriteException(error); }
                        offset += count;
                    }
                }
                finally { ArrayPool<byte>.Shared.Return(copy); }
            }

            private static void InvokeStorage(Action action)
            {
                try { action(); }
                catch (Exception error) { throw new SaveStorageWriteException(error); }
            }
        }
    }
}
