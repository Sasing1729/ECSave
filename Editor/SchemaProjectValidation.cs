using System;
using System.Collections.Generic;
using System.IO;
using ECSave.Schema;
using static ECSave.Editor.SchemaProjectFiles;
using static ECSave.Editor.SchemaScopeReader;

namespace ECSave.Editor
{
    internal static class SchemaProjectValidation
    {
        internal static void ValidatePlayerBuild(string project, bool strictBaseline, string reference, Action<string> warning,
            Func<Type, bool> includesScope)
        {
            string path = Path.Combine(project, DefaultLock);
            var candidates = ReadScopes(new HashSet<string>(StringComparer.Ordinal), allowEmpty: true, includesScope);
            string generated = Path.Combine(project, GeneratedDirectory, LockDataPublisher.SourceName);
            if (candidates.Count == 0 && !File.Exists(path) && !File.Exists(generated)) return;

            var current = ReadLock(path);
            SchemaUpdate.RequireValid(current);
            ValidateCurrentBuildInputs(project, current, candidates, allScopes: false, release: false);
            ValidateBuildHistory(current, strictBaseline, reference,
                comparison => ReadBaseline(project, path, comparison, current), warning);
        }

        internal static void ValidateBuildHistory(LockFile current, bool strictBaseline, string reference,
            Func<string, LockFile> readBaseline, Action<string> warning)
        {
            bool initialSchema = SchemaBaseline.IsInitial(current);
            bool requiresBaseline = strictBaseline && !initialSchema;
            string comparison = initialSchema && (string.IsNullOrWhiteSpace(reference) || reference == "HEAD") ? null : reference;
            if (requiresBaseline && (string.IsNullOrWhiteSpace(reference) || reference == "HEAD"))
                throw new ArgumentException("Set ECSAVE_SCHEMA_BASELINE to a prior trusted Git commit or lock file before building in CI or release mode.");
            LockFile baseline;
            try { baseline = readBaseline(comparison); }
            catch (SchemaBaselineUnavailableException error) when (!requiresBaseline && comparison == null)
            {
                warning($"ECSave history was not verified. {error.Message}");
                return;
            }
            SchemaUpdate.RequireValid(baseline);
            SchemaBaseline.RequirePreserved(baseline, current);
        }

        internal static void ValidateCurrentBuildInputs(string project, LockFile current, List<CurrentSchemaType> candidates,
            bool allScopes, bool release)
        {
            SchemaUpdate.RequireCurrentMatches(current, candidates, allScopes, release);
            RequireGeneratedMatches(project, current);
        }
    }
}
