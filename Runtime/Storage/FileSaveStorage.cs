using System;
using System.IO;
using System.Threading;

namespace ECSave
{
    public sealed class FileSaveStorage : ISaveStorage
    {
        private static readonly object[] CommitGates = CreateCommitGates();
        private readonly Action<string, string, string> _replace;
        private readonly string _directory;
        private readonly object _commitGate;

        public string Path { get; }

        public FileSaveStorage(string path) : this(path, File.Replace) { }

        internal FileSaveStorage(string path, Action<string, string, string> replace)
        {
            if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("A save file path is required.", nameof(path));
            Path = System.IO.Path.GetFullPath(path);
            if (string.IsNullOrEmpty(System.IO.Path.GetFileName(Path)))
                throw new ArgumentException("The save path must identify a file.", nameof(path));
            _directory = System.IO.Path.GetDirectoryName(Path);
            _commitGate = CommitGates[StringComparer.OrdinalIgnoreCase.GetHashCode(Path) & (CommitGates.Length - 1)];
            _replace = replace;
        }

        public Stream OpenWrite()
        {
            Directory.CreateDirectory(_directory);
            return new StagedFile(this, TemporaryPath());
        }

        public void CommitWrite(Stream stream)
        {
            StagedFile staged = BeginCompletion(stream);
            string path = staged.Name;
            try
            {
                using (staged) staged.Flush(flushToDisk: true);
                lock (_commitGate)
                {
                    if (File.Exists(Path)) ReplaceCommittedFile(path);
                    else File.Move(path, Path);
                }
            }
            finally { TryDelete(path); }
        }

        public void AbortWrite(Stream stream)
        {
            StagedFile staged = BeginCompletion(stream);
            string path = staged.Name;
            try { staged.Dispose(); }
            finally { TryDelete(path); }
        }

        public Stream OpenRead() => new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

        private void ReplaceCommittedFile(string staged)
        {
            string backup = TemporaryPath();
            try { _replace(staged, Path, backup); }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
            {
                if (!File.Exists(Path) && File.Exists(backup))
                {
                    try { File.Move(backup, Path); }
                    catch (Exception restoreFailure) when (restoreFailure is IOException or UnauthorizedAccessException)
                    {
                        throw new IOException($"The previous save remains at '{backup}'. Could not restore it to '{Path}'.",
                            new AggregateException(failure, restoreFailure));
                    }
                }
                throw;
            }
            TryDelete(backup);
        }

        private string TemporaryPath() => Path + "." + Guid.NewGuid().ToString("N") + ".tmp";

        private StagedFile BeginCompletion(Stream stream)
        {
            if (stream is not StagedFile staged || !ReferenceEquals(this, staged.Owner))
                throw new ArgumentException("Use the stream returned by this storage's OpenWrite.", nameof(stream));
            if (!staged.TryBeginCompletion())
                throw new InvalidOperationException("The staged write has already completed.");
            return staged;
        }

        private static object[] CreateCommitGates()
        {
            var gates = new object[64];
            for (int index = 0; index < gates.Length; index++) gates[index] = new object();
            return gates;
        }

        private static void TryDelete(string path)
        {
            try { File.Delete(path); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private sealed class StagedFile : FileStream
        {
            internal readonly FileSaveStorage Owner;
            private int _completed;

            internal StagedFile(FileSaveStorage owner, string path)
                : base(path, FileMode.CreateNew, FileAccess.Write, FileShare.None) => Owner = owner;

            internal bool TryBeginCompletion() => Interlocked.Exchange(ref _completed, 1) == 0;
        }
    }
}
