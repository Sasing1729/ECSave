using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using ECSave.Application.Registry;
using ECSave.Application.Load;
using ECSave.Model;
using ECSave.Registration;
using ECSave.Schema;
using UnityEditor;
using UnityEditor.Compilation;
using Unity.Collections.LowLevel.Unsafe;
using UnityEngine;

using static ECSave.Editor.SchemaProjectFiles;
using static ECSave.Editor.SchemaScopeReader;
using static ECSave.Editor.SchemaProjectValidation;
using static ECSave.Editor.SchemaProjectUpdate;
namespace ECSave.Editor
{
    public static class SchemaCli
    {
        private const string EntryPoint = "ECSave.Editor.SchemaCli.Run";

        public static void Run()
        {
            EditorApplication.Exit(RunProjectCommand(ReadCommandLineArguments(Environment.GetCommandLineArgs()), Console.WriteLine));
        }

        internal static string[] ReadCommandLineArguments(string[] arguments)
        {
            int entry = Array.IndexOf(arguments, EntryPoint);
            if (entry < 0) return Array.Empty<string>();
            int end = arguments.Length;
            while (end - entry > 2 && arguments[end - 2] is "-hubSessionId" or "-accessToken") end -= 2;
            return arguments.Skip(entry + 1).Take(end - entry - 1).ToArray();
        }

        internal static int RunProjectCommand(string[] arguments, Action<string> output)
        {
            string project = Directory.GetParent(UnityEngine.Application.dataPath).FullName;
            return RunCommand(project, arguments, output);
        }

        internal static int RunCommand(string project, string[] arguments, Action<string> output)
        {
            try
            {
                if (arguments.Length >= 2 && arguments[0] == "schema" && arguments[1] == "show")
                    return Show(project, arguments, output);
                if (arguments.Length >= 2 && arguments[0] == "schema" && arguments[1] == "validate")
                    return Validate(project, arguments, output);
                if (arguments.Length >= 2 && arguments[0] == "schema" && arguments[1] == "confirm")
                    return Confirm(project, arguments, output);
                if (arguments.Length >= 2 && arguments[0] == "schema" && arguments[1] == "diff")
                    return Diff(project, arguments, output);
                if (arguments.Length >= 2 && arguments[0] == "schema" && arguments[1] == "resolve")
                    return Resolve(project, arguments, output);
                var options = ReadOptions(arguments);
                return Update(project, options.LockPath, options.Scopes, output) ? 0 : 2;
            }
            catch (SchemaUpdateException error)
            {
                output($"{error.DiagnosticId} error: {error.Message}");
                return error.ExitCode;
            }
            catch (ArgumentException error)
            {
                output(error.Message);
                return 3;
            }
            catch (Exception error)
            {
                output($"ECSave schema command failed. {error.GetType().Name}: {error.Message}");
                return 4;
            }
        }

        private static int Show(string project, string[] arguments, Action<string> output)
        {
            string file = null;
            string type = null;
            for (int index = 2; index < arguments.Length; index += 2)
            {
                string value = ReadOptionValue(arguments, index);
                if (arguments[index] == "--lock" && file == null) file = value;
                else if (arguments[index] == "--type" && type == null) type = value;
                else throw new ArgumentException($"Unexpected option '{arguments[index]}'. Usage: schema show [--type <name>] [--lock <path>]");
            }

            string path = Path.GetFullPath(Path.Combine(project, file ?? DefaultLock));
            SchemaShow.Write(ReadLock(path), type, output);
            return 0;
        }

        private static int Validate(string project, string[] arguments, Action<string> output)
        {
            string file = null;
            string reference = null;
            var flags = new HashSet<string>(StringComparer.Ordinal);
            var scopes = new HashSet<string>(StringComparer.Ordinal);
            for (int index = 2; index < arguments.Length; index++)
            {
                string option = arguments[index];
                if (option is "--ci" or "--release" or "--warnings-as-errors")
                {
                    if (!flags.Add(option)) throw new ArgumentException($"Duplicate option '{option}'.");
                    continue;
                }
                string value = ReadOptionValue(arguments, index++);
                if (option == "--lock" && file == null) file = value;
                else if (option == "--baseline" && reference == null) reference = value;
                else if (option == "--scope") scopes.Add(value);
                else throw new ArgumentException($"Unexpected option '{option}'.");
            }
            bool release = flags.Contains("--release");
            if (release && scopes.Count == 0)
                throw new ArgumentException("Specify at least one --scope for release validation.");

            string path = Path.GetFullPath(Path.Combine(project, file ?? DefaultLock));
            var current = ReadLock(path);
            var baseline = ReadBaseline(project, path, reference, current);
            SchemaUpdate.RequireValid(baseline);
            SchemaUpdate.RequireValid(current);
            SchemaBaseline.RequirePreserved(baseline, current);
            if (flags.Contains("--ci") && SchemaGit.HasUncommittedLock(project, path))
                throw new SchemaUpdateException("ECSS012", $"Commit '{path}' before running schema validate --ci.");

            var candidates = ReadScopes(scopes);
            ValidateCurrentBuildInputs(project, current, candidates, scopes.Count == 0, release);

            var warnings = SchemaBaseline.FindPossibleRenames(baseline, current).ToArray();
            foreach (string warning in warnings) output(warning);
            if (warnings.Length != 0 && flags.Contains("--warnings-as-errors")) return 1;
            output("ECSave schema validation succeeded.");
            return 0;
        }

        private static int Confirm(string project, string[] arguments, Action<string> output)
        {
            string file = null;
            string version = null;
            bool dryRun = false;
            var scopes = new HashSet<string>(StringComparer.Ordinal);
            for (int index = 2; index < arguments.Length; index++)
            {
                string option = arguments[index];
                if (option == "--dry-run" && !dryRun)
                {
                    dryRun = true;
                    continue;
                }
                if (option.StartsWith("--version=", StringComparison.Ordinal) && version == null)
                {
                    version = option.Substring("--version=".Length);
                    continue;
                }
                string value = ReadOptionValue(arguments, index++);
                if (option == "--lock" && file == null) file = value;
                else if (option == "--version" && version == null) version = value;
                else if (option == "--scope") scopes.Add(value);
                else throw new ArgumentException($"Unexpected option '{option}'.");
            }
            if (!ReleaseIdentifier.IsValid(version) || scopes.Count == 0)
                throw new ArgumentException("Specify a valid --version and at least one --scope for schema confirm.");

            string path = Path.GetFullPath(Path.Combine(project, file ?? DefaultLock));
            if (!File.Exists(path)) throw new ArgumentException($"Lock '{path}' was not found. Run schema update.");
            string original = File.ReadAllText(path, Utf8);
            var current = ParseLock(original, path);
            var baseline = ReadBaseline(project, path, null, current);
            SchemaUpdate.RequireValid(baseline);
            SchemaUpdate.RequireValid(current);
            SchemaBaseline.RequirePreserved(baseline, current);
            var candidates = ReadScopes(scopes);
            SchemaUpdate.RequireCurrentMatches(current, candidates, false, false);
            RequireGeneratedMatches(project, current);

            var names = new HashSet<string>(candidates.Select(candidate => candidate.Name), StringComparer.Ordinal);
            var selected = current.Types.Where(type => names.Contains(type.FullName)).OrderBy(type => type.TypeKey).ToArray();
            foreach (var type in selected)
            {
                string change = type.ConfirmedVersion ?? $"unconfirmed -> {version}";
                output($"{TypeKeyFormatter.Format(type.TypeKey)} {type.FullName}: {change}");
            }
            var changed = current.Confirm(version, selected.Select(type => type.TypeKey));
            SchemaUpdate.RequireValid(current);
            SchemaBaseline.RequirePreserved(baseline, current);
            if (!dryRun && changed.Count != 0)
                Publish(current, original, path, Path.Combine(project, GeneratedDirectory), ResolveRuntimeAssembly());
            output(dryRun ? $"Dry run: {changed.Count} TypeKeys would be confirmed." : $"{changed.Count} TypeKeys newly confirmed.");
            return 0;
        }

        private static int Diff(string project, string[] arguments, Action<string> output)
        {
            string file = null;
            string reference = null;
            var scopes = new HashSet<string>(StringComparer.Ordinal);
            for (int index = 2; index < arguments.Length; index += 2)
            {
                string value = ReadOptionValue(arguments, index);
                string option = arguments[index];
                if (option == "--lock" && file == null) file = value;
                else if (option == "--baseline" && reference == null) reference = value;
                else if (option == "--scope") scopes.Add(value);
                else throw new ArgumentException($"Unexpected option '{option}'.");
            }
            string path = Path.GetFullPath(Path.Combine(project, file ?? DefaultLock));
            var current = File.Exists(path) ? ReadLock(path) : new LockFile();
            var baseline = ReadBaseline(project, path, reference, current);
            var candidates = ReadScopes(scopes);
            SchemaDiff.Write(baseline, current, candidates, scopes.Count == 0, output);
            return 0;
        }

        private static int Resolve(string project, string[] arguments, Action<string> output)
        {
            string file = null;
            string keyText = null;
            string keep = null;
            string version = null;
            bool dryRun = false;
            for (int index = 2; index < arguments.Length; index++)
            {
                string option = arguments[index];
                if (option == "--dry-run" && !dryRun)
                {
                    dryRun = true;
                    continue;
                }
                string value = ReadOptionValue(arguments, index++);
                if (option == "--lock" && file == null) file = value;
                else if (option == "--type-key" && keyText == null) keyText = value;
                else if (option == "--keep" && keep == null) keep = value;
                else if (option == "--confirmed-version" && version == null) version = value;
                else throw new ArgumentException($"Unexpected option '{option}'.");
            }
            if (!TypeKeyFormatter.TryParse(keyText, out ulong key) || key == 0 || (keep == null) == (version == null) ||
                version != null && !ReleaseIdentifier.IsValid(version))
                throw new ArgumentException("Specify --type-key and either --keep or a valid --confirmed-version for schema resolve.");

            string path = Path.GetFullPath(Path.Combine(project, file ?? DefaultLock));
            if (!File.Exists(path)) throw new ArgumentException($"Lock '{path}' was not found. Run schema update.");
            string original = File.ReadAllText(path, Utf8);
            var current = version == null ? ParseLock(original, path) : ReadConfirmationConflict(original, path, key);
            string baselineSource = SchemaGit.ReadCommittedLock(project, path, "HEAD", allowMissingHeadLock: true);
            var baseline = baselineSource == null ? new LockFile() : ParseLock(baselineSource, "HEAD");
            SchemaUpdate.RequireValid(baseline);
            if (keep != null)
            {
                var affected = current.Types.Where(type => type.TypeKey == key && type.FullName != keep).ToArray();
                using var random = RandomNumberGenerator.Create();
                SchemaConflicts.ResolveTypeKey(current, baseline, key, keep, MakeTypeKeySource(random));
                output($"{keep} keeps {TypeKeyFormatter.Format(key)}.");
                foreach (var type in affected.OrderBy(type => type.FullName, StringComparer.Ordinal))
                    output(dryRun ? $"{type.FullName} would receive a new TypeKey." : $"{type.FullName}: {TypeKeyFormatter.Format(type.TypeKey)}");
            }
            else
            {
                var stages = SchemaGit.ReadMergeLocks(project, path);
                var ancestor = stages.Ancestor == null ? new LockFile() : ParseLock(stages.Ancestor, "Git merge ancestor");
                var first = ParseLock(stages.First, "Git merge stage 2");
                var second = ParseLock(stages.Second, "Git merge stage 3");
                SchemaUpdate.RequireValid(ancestor);
                SchemaUpdate.RequireValid(first);
                SchemaUpdate.RequireValid(second);
                SchemaConflicts.ResolveConfirmation(current, ancestor, first, second, key, version);
                SchemaBaseline.RequirePreserved(ancestor, current);
                var previouslyConfirmed = baseline.Types.Concat(baseline.ArchivedTypes).SingleOrDefault(type => type.TypeKey == key);
                if (previouslyConfirmed != null) previouslyConfirmed.ConfirmedVersion = version;
                output($"{TypeKeyFormatter.Format(key)} confirmedVersion: {version}");
            }
            SchemaUpdate.RequireValid(current);
            SchemaBaseline.RequirePreserved(baseline, current);
            MigrationPlans.Build(current);
            if (!dryRun) Publish(current, original, path, Path.Combine(project, GeneratedDirectory), ResolveRuntimeAssembly());
            return 0;
        }

        private static LockFile ReadConfirmationConflict(string source, string origin, ulong key)
        {
            try { return SchemaConflicts.ReadConfirmationConflict(source, key); }
            catch (Exception error) when (error is FormatException or NotSupportedException or OverflowException)
            {
                throw new SchemaUpdateException("ECSS006", $"Cannot read '{origin}'. {error.Message}");
            }
        }

        private static string ReadOptionValue(string[] arguments, int index)
        {
            if (index + 1 >= arguments.Length || arguments[index + 1].StartsWith("--", StringComparison.Ordinal) ||
                string.IsNullOrWhiteSpace(arguments[index + 1]))
                throw new ArgumentException($"Expected a value after '{arguments[index]}'.");
            return arguments[index + 1];
        }

        private static (string LockPath, HashSet<string> Scopes) ReadOptions(string[] args)
        {
            if (args.Length < 2 || args[0] != "schema" || args[1] != "update")
                throw new ArgumentException("Usage: schema <update|validate|resolve|diff|show|confirm>");
            var scopes = new HashSet<string>(StringComparer.Ordinal);
            string path = null;
            for (int i = 2; i < args.Length; i += 2)
            {
                string value = ReadOptionValue(args, i);
                if (args[i] == "--scope") scopes.Add(value);
                else if (args[i] == "--lock" && path == null) path = value;
                else throw new ArgumentException($"Unexpected option '{args[i]}'.");
            }
            return (path ?? DefaultLock, scopes);
        }

    }
}
