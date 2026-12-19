using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEditor.Compilation;
using UnityEngine;

namespace ECSave.Editor
{
    internal sealed class SchemaBuildValidation : IPreprocessBuildWithReport
    {
        public int callbackOrder => 0;

        public void OnPreprocessBuild(BuildReport report)
        {
            bool development = (report.summary.options & BuildOptions.Development) != 0;
            string ci = Environment.GetEnvironmentVariable("CI");
            bool continuousIntegration = !string.IsNullOrWhiteSpace(ci) && ci != "0" &&
                !string.Equals(ci, "false", StringComparison.OrdinalIgnoreCase);
            string baseline = Environment.GetEnvironmentVariable("ECSAVE_SCHEMA_BASELINE");
            string project = Directory.GetParent(UnityEngine.Application.dataPath).FullName;
            bool includesTests = (report.summary.options & BuildOptions.IncludeTestAssemblies) != 0;
            var playerAssemblies = new HashSet<string>(CompilationPipeline.GetAssemblies(
                AssembliesType.PlayerWithoutTestAssemblies).Select(assembly => assembly.name),
                StringComparer.Ordinal);
            var editorAssemblies = new HashSet<string>(CompilationPipeline.GetAssemblies(AssembliesType.Editor).Select(assembly => assembly.name),
                StringComparer.Ordinal);
            editorAssemblies.ExceptWith(playerAssemblies);
            try
            {
                SchemaProjectValidation.ValidatePlayerBuild(project, RequiresTrustedBaseline(continuousIntegration, development, includesTests), baseline,
                    message => Debug.LogWarning(message), type => !editorAssemblies.Contains(type.Assembly.GetName().Name));
            }
            catch (SchemaUpdateException error)
            {
                throw new BuildFailedException($"{error.DiagnosticId} error: {error.Message}");
            }
            catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException)
            {
                throw new BuildFailedException($"ECSave schema validation failed. {error.Message}");
            }
        }

        internal static bool RequiresTrustedBaseline(bool ci, bool development, bool includesTests) =>
            ci || (!development && !includesTests);
    }
}
