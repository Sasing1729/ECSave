using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using ECSave.Schema;
using static ECSave.Editor.SchemaProjectFiles;
using static ECSave.Editor.SchemaScopeReader;
using static ECSave.Editor.SchemaProjectValidation;

namespace ECSave.Editor
{
    internal static class SchemaProjectUpdate
    {
        internal static (bool Ready, bool CanUpdate, string Message) InspectSetup(string project, Type scope,
            Action<string> preview = null, Action<string> stamp = null,
            Func<string, IReadOnlyList<string>> otherScopes = null)
        {
            string path = Path.Combine(project, DefaultLock);
            try
            {
                var candidates = ReadScopes(new HashSet<string>(StringComparer.Ordinal) { scope.FullName });
                string previous = ReadOptional(path);
                string generated = ReadOptional(Path.Combine(project, GeneratedDirectory, LockDataPublisher.SourceName));
                if (previous == null && generated != null)
                    return (false, false, "Restore the matching ECSave.lock.json from version control or a backup.");
                var current = previous == null ? new LockFile() : ParseLock(previous, path);
                SchemaUpdate.RequireValid(current);
                if (preview != null)
                    SchemaDiff.Write(current, current, candidates, allScopes: false, preview, preview: true,
                        reviewed: lockFile => stamp?.Invoke(ReviewStamp(previous, generated, lockFile)), otherScopes: otherScopes,
                        reportFailureInStatus: true);
                if (previous == null)
                    return (false, true, "Review the preview, then select Update schema to create the project lock.");
                try
                {
                    ValidateCurrentBuildInputs(project, current, candidates, allScopes: false, release: false);
                    return (true, true, "The selected SaveScope and generated lock are ready.");
                }
                catch (SchemaUpdateException error) { return (false, true, $"{error.DiagnosticId} · {error.Message}"); }
            }
            catch (SchemaUpdateException error) { return (false, false, $"{error.DiagnosticId} · {error.Message}"); }
            catch (Exception error)
            {
                return (false, false, $"Could not inspect '{scope.FullName}'. {error.Message}");
            }
        }

        private static string ReviewStamp(string previous, string generated, LockFile proposed) =>
            Fingerprint(previous) + Fingerprint(generated) + Fingerprint(proposed.ToJson());

        private static string Fingerprint(string contents) => contents == null ? "-" :
            Convert.ToBase64String(Sha256.Hash(Utf8.GetBytes(contents)));

        internal static Func<ulong> MakeTypeKeySource(RandomNumberGenerator random)
        {
            var sample = new byte[sizeof(ulong)];
            return () =>
            {
                random.GetBytes(sample);
                return BinaryPrimitives.ReadUInt64LittleEndian(sample);
            };
        }

        internal static bool UpdateReviewedScope(string project, string scope, string reviewedStamp, Action<string> output)
        {
            if (string.IsNullOrEmpty(reviewedStamp) || string.IsNullOrEmpty(scope))
            {
                output("Review the selected scope before updating.");
                return false;
            }
            try
            {
                return Update(project, DefaultLock, new HashSet<string>(StringComparer.Ordinal) { scope }, output, reviewedStamp);
            }
            catch (SchemaUpdateException error)
            {
                output($"{error.DiagnosticId} error: {error.Message}");
                return false;
            }
            catch (Exception error)
            {
                output($"Schema update failed. {error.Message}");
                return false;
            }
        }

        internal static bool Update(string project, string lockPath, HashSet<string> scopes,
            Action<string> output, string reviewedStamp = null)
        {
            var candidates = ReadScopes(scopes);
            string path = Path.GetFullPath(Path.Combine(project, lockPath));
            string outputDirectory = Path.Combine(project, GeneratedDirectory);
            string previous = File.Exists(path) ? File.ReadAllText(path, Utf8) : null;
            if (previous == null && File.Exists(Path.Combine(outputDirectory, LockDataPublisher.SourceName)))
                throw new SchemaUpdateException("ECSS009",
                    $"Generated lock data exists but '{path}' is missing. Restore the matching lock before allocating TypeKeys.", 2);
            var existing = previous == null ? new LockFile() : ParseLock(previous, path);
            if (reviewedStamp != null)
            {
                var plan = SchemaDiff.PlanPreview(existing, candidates, scopes.Count == 0);
                if (reviewedStamp != ReviewStamp(previous, ReadOptional(Path.Combine(outputDirectory, LockDataPublisher.SourceName)), plan))
                {
                    output("The files or registrations changed. Review the refreshed changes before updating.");
                    return false;
                }
            }
            using var random = RandomNumberGenerator.Create();
            var allocate = MakeTypeKeySource(random);
            var keys = existing.AllTypeKeys();
            if (keys.Distinct().Count() != keys.Length)
            {
                string committed = SchemaGit.ReadCommittedLock(project, path, "HEAD", allowMissingHeadLock: true);
                var baseline = committed == null ? new LockFile() : ParseLock(committed, "HEAD");
                SchemaUpdate.RequireValid(baseline);
                SchemaConflicts.ResolveUnambiguous(existing, baseline, allocate);
                SchemaBaseline.RequirePreserved(baseline, existing);
            }
            var updated = SchemaUpdate.Update(existing, candidates, scopes.Count == 0, allocate);
            Publish(updated, previous, path, outputDirectory, ResolveRuntimeAssembly());
            output($"ECSave schema update completed. {updated.Types.Count} active types, {updated.ArchivedTypes.Count} archived.");
            return true;
        }
    }
}
