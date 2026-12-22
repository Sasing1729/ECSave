using System;
using System.IO;
using System.Linq;
using System.Text;
using ECSave.Schema;
using UnityEditor;
using UnityEditor.Compilation;

namespace ECSave.Editor
{
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
    internal static class SchemaProjectFiles
    {
        internal const string DefaultLock = "ECSave.lock.json";
        internal const string GeneratedDirectory = "Assets/ECSaveGenerated";
        internal static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
        internal static string ReadOptional(string path) => File.Exists(path) ? File.ReadAllText(path, Utf8) : null;

        internal static void RequireGeneratedMatches(string project, LockFile current)
        {
            string generated = Path.Combine(project, GeneratedDirectory, LockDataPublisher.SourceName);
            if (!File.Exists(generated) || File.ReadAllText(generated, Utf8).Replace("\r\n", "\n") != LockDataEmitter.Emit(current))
                throw new SchemaUpdateException("ECSS010", "The generated lock data is missing or out of date. Run schema update.");

        }

        internal static LockFile ReadBaseline(string project, string path, string reference, LockFile current)
        {
            if (reference != null)
            {
                string baselinePath = Path.GetFullPath(Path.Combine(project, reference));
                if (File.Exists(baselinePath)) return ReadLock(baselinePath);
            }
            string fromGit = SchemaGit.ReadCommittedLock(project, path, reference ?? "HEAD", reference == null && SchemaBaseline.IsInitial(current));
            return fromGit == null ? new LockFile() : ParseLock(fromGit, reference ?? "HEAD");
        }

        internal static LockFile ReadLock(string path)
        {
            if (!File.Exists(path))
                throw new ArgumentException($"Lock '{path}' was not found. Run schema update or specify an existing lock with --lock.");
            return ParseLock(File.ReadAllText(path, Utf8), path);
        }

        internal static LockFile ParseLock(string source, string origin)
        {
            try { return LockFile.Parse(source); }
            catch (Exception error) when (error is FormatException or NotSupportedException or OverflowException)
            {
                throw new SchemaUpdateException("ECSS006", $"Cannot read '{origin}'. {error.Message}");
            }
        }

        internal static Guid ResolveRuntimeAssembly()
        {
            var project = CompilationPipeline.GetProjects(ProjectTarget.Editor)
                .FirstOrDefault(candidate => candidate.name == "ECSave.Runtime");
            if (project == null)
                throw new InvalidOperationException("The ECSave.Runtime project was not found.");

            string path = AssetDatabase.FindAssets($"{project.name} t:asmdef")
                .Select(AssetDatabase.GUIDToAssetPath)
                .FirstOrDefault(candidate => Path.GetFileNameWithoutExtension(candidate) == project.name);
            string reference = path == null ? null : AssetDatabase.AssetPathToGUID(path);
            if (!Guid.TryParseExact(reference, "N", out var assemblyGuid))
                throw new InvalidOperationException("The ECSave.Runtime assembly definition asset was not found.");
            return assemblyGuid;
        }

        internal static void Publish(LockFile updated, string previous, string path, string outputDirectory, Guid assemblyGuid)
        {
            string next = updated.ToJson();
            if (next == previous)
            {
                LockDataPublisher.Publish(updated, outputDirectory, assemblyGuid, () => RequireUnchangedLock(path, previous));
                return;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            string pending = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(pending, next, Utf8);
                LockDataPublisher.Publish(updated, outputDirectory, assemblyGuid, () =>
                {
                    if (previous == null) File.Move(pending, path);
                    else
                    {
                        RequireUnchangedLock(path, previous);
                        AtomicFileReplacement.Replace(pending, path);
                    }
                });
            }
            finally { File.Delete(pending); }
        }

        private static void RequireUnchangedLock(string path, string previous)
        {
            if (ReadOptional(path) != previous)
                throw new InvalidOperationException("The lock was changed by another process during schema update.");
        }
    }
}
