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

namespace ECSave.Editor
{
    public static class SchemaCli
    {
        private const string EntryPoint = "ECSave.Editor.SchemaCli.Run";
        internal const string DefaultLock = "ECSave.lock.json";
        internal const string GeneratedDirectory = "Assets/ECSaveGenerated";
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);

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

        internal static int RunCommand(string project, string[] arguments, Action<string> output, string reviewedStamp = null)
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
                var candidates = ReadScopes(options.Scopes);
                string path = Path.GetFullPath(Path.Combine(project, options.LockPath));
                string outputDirectory = Path.Combine(project, GeneratedDirectory);
                string previous = File.Exists(path) ? File.ReadAllText(path, Utf8) : null;
                if (previous == null && File.Exists(Path.Combine(outputDirectory, LockDataPublisher.SourceName)))
                    throw new SchemaUpdateException("ECSS009",
                        $"Generated lock data exists but '{path}' is missing. Restore the matching lock before allocating TypeKeys.", 2);
                var existing = previous == null ? new LockFile() : ParseLock(previous, path);
                if (reviewedStamp != null)
                {
                    var plan = SchemaDiff.PlanPreview(existing, candidates, options.Scopes.Count == 0);
                    if (reviewedStamp != ReviewStamp(previous, ReadOptional(Path.Combine(outputDirectory, LockDataPublisher.SourceName)), plan))
                    {
                        output("The files or registrations changed. Review the refreshed changes before updating.");
                        return 2;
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
                var updated = SchemaUpdate.Update(existing, candidates, options.Scopes.Count == 0, allocate);
                Publish(updated, previous, path, outputDirectory, ResolveRuntimeAssembly());
                output($"ECSave schema update completed. {updated.Types.Count} active types, {updated.ArchivedTypes.Count} archived.");
                return 0;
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
            if (strictBaseline && (string.IsNullOrWhiteSpace(reference) || reference == "HEAD"))
                throw new ArgumentException("Set ECSAVE_SCHEMA_BASELINE to a prior trusted Git commit or lock file before building in CI or release mode.");
            LockFile baseline;
            try { baseline = readBaseline(reference); }
            catch (SchemaBaselineUnavailableException error) when (!strictBaseline && reference == null)
            {
                warning($"ECSave history was not verified. {error.Message}");
                return;
            }
            SchemaUpdate.RequireValid(baseline);
            SchemaBaseline.RequirePreserved(baseline, current);
        }

        private static void ValidateCurrentBuildInputs(string project, LockFile current, List<CurrentSchemaType> candidates,
            bool allScopes, bool release)
        {
            SchemaUpdate.RequireCurrentMatches(current, candidates, allScopes, release);
            RequireGeneratedMatches(project, current);
        }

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

        private static string ReadOptional(string path) => File.Exists(path) ? File.ReadAllText(path, Utf8) : null;

        private static string ReviewStamp(string previous, string generated, LockFile proposed) =>
            Fingerprint(previous) + Fingerprint(generated) + Fingerprint(proposed.ToJson());

        private static string Fingerprint(string contents) => contents == null ? "-" :
            Convert.ToBase64String(Sha256.Hash(Utf8.GetBytes(contents)));

        internal static Dictionary<string, List<string>> ReadScopeUsage(IEnumerable<Type> scopes)
        {
            var usage = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            var reader = new DeclarationReader();
            foreach (Type type in scopes)
            {
                if (!GeneratedConfigurations.TryGet(type, out _)) continue;
                SaveScope scope = null;
                try
                {
                    scope = (SaveScope)ScriptableObject.CreateInstance(type);
                    var definition = scope.BuildGeneratedForTool(reader);
                    var typeNames = definition.Registrations.Select(item => item.Type.FullName)
                        .Concat(definition.IdentityTypes.Select(item => item.FullName)).Distinct();
                    foreach (string name in typeNames)
                    {
                        if (!usage.TryGetValue(name, out var names)) usage.Add(name, names = new List<string>());
                        names.Add(type.FullName);
                    }
                }
                catch (Exception) { }
                finally { if (scope != null) UnityEngine.Object.DestroyImmediate(scope); }
            }
            return usage;
        }

        private static void RequireGeneratedMatches(string project, LockFile current)
        {
            string generated = Path.Combine(project, GeneratedDirectory, LockDataPublisher.SourceName);
            if (!File.Exists(generated) || File.ReadAllText(generated, Utf8).Replace("\r\n", "\n") != LockDataEmitter.Emit(current))
                throw new SchemaUpdateException("ECSS010", "The generated lock data is missing or out of date. Run schema update.");

        }

        internal static void PublishLegacySingletonApproval(string project, Type scope, Type component,
            ushort gameDataVersion, string worldIdentity, string frameSha256, int? entityIndex)
        {
            string path = Path.Combine(project, DefaultLock);
            string original = File.ReadAllText(path, Utf8);
            var current = ParseLock(original, path);
            ValidateCurrentBuildInputs(project, current, ReadScopes(new HashSet<string>(StringComparer.Ordinal) { scope.FullName }),
                allScopes: false, release: false);
            var instance = (SaveScope)ScriptableObject.CreateInstance(scope);
            try
            {
                var definition = instance.Build();
                var registration = definition.Registrations.Single(type => type.Type == component && type.RestoreToExistingSingleton);
                if (gameDataVersion > definition.GameDataVersion)
                    throw new ArgumentException("The approved game data version cannot exceed the current SaveScope version.");
                var type = current.Types.Single(entry => entry.Kind == "component" && entry.FullName == component.FullName);
                var match = registration.Match;
                var condition = SingletonRestoreSignature.ForCondition(in match);
                var approval = new LockLegacySingletonApproval
                {
                    Scope = scope.Assembly.GetName().Name + ":" + scope.FullName, TypeKey = type.TypeKey,
                    GameDataVersion = gameDataVersion, WorldIdentity = worldIdentity, FrameSha256 = frameSha256,
                    EntityIndex = entityIndex, ConditionLow = condition.Low, ConditionHigh = condition.High,
                };
                current.LegacySingletonApprovals.RemoveAll(a => a.Scope == approval.Scope && a.TypeKey == approval.TypeKey &&
                    a.GameDataVersion == approval.GameDataVersion && a.WorldIdentity == approval.WorldIdentity &&
                    string.Equals(a.FrameSha256, approval.FrameSha256, StringComparison.OrdinalIgnoreCase));
                current.LegacySingletonApprovals.Add(approval);
                var validated = LockFile.Parse(current.ToJson());
                Publish(validated, original, path, Path.Combine(project, GeneratedDirectory), ResolveRuntimeAssembly());
            }
            finally { UnityEngine.Object.DestroyImmediate(instance); }
        }

        internal static SingletonConditionApproval InspectSingletonConditionChange(string project, Type scope,
            Type component, string file, out string[] typeNames)
        {
            var schema = ReadLock(Path.Combine(project, DefaultLock));
            ulong key = schema.Types.Single(entry => entry.Kind == "component" && entry.FullName == component.FullName).TypeKey;
            var instance = (SaveScope)ScriptableObject.CreateInstance(scope);
            try { return LegacySingletonMigration.InspectConditionChange(() => File.OpenRead(file), instance, key, out typeNames); }
            finally { UnityEngine.Object.DestroyImmediate(instance); }
        }

        internal static void PublishSingletonConditionApproval(string project, Type scope, Type component,
            string file, in SingletonConditionApproval reviewed)
        {
            string path = Path.Combine(project, DefaultLock);
            string original = File.ReadAllText(path, Utf8);
            var schema = ParseLock(original, path);
            ValidateCurrentBuildInputs(project, schema, ReadScopes(new HashSet<string>(StringComparer.Ordinal) { scope.FullName }),
                allScopes: false, release: false);
            var current = InspectSingletonConditionChange(project, scope, component, file, out _);
            if (current.Scope != reviewed.Scope || current.Saved != reviewed.Saved || current.Current != reviewed.Current)
                throw new InvalidOperationException("The saved group or current conditions changed. Review the approval again.");
            var approval = new LockSingletonConditionApproval
            {
                Scope = current.Scope, SavedLow = current.Saved.Low, SavedHigh = current.Saved.High,
                CurrentLow = current.Current.Low, CurrentHigh = current.Current.High,
            };
            if (schema.SingletonConditionApprovals.Any(a => a.Scope == approval.Scope &&
                a.SavedLow == approval.SavedLow && a.SavedHigh == approval.SavedHigh &&
                a.CurrentLow == approval.CurrentLow && a.CurrentHigh == approval.CurrentHigh)) return;
            schema.SingletonConditionApprovals.Add(approval);
            Publish(LockFile.Parse(schema.ToJson()), original, path, Path.Combine(project, GeneratedDirectory), ResolveRuntimeAssembly());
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

        private static LockFile ReadBaseline(string project, string path, string reference, LockFile current)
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

        private static LockFile ParseLock(string source, string origin)
        {
            try { return LockFile.Parse(source); }
            catch (Exception error) when (error is FormatException or NotSupportedException or OverflowException)
            {
                throw new SchemaUpdateException("ECSS006", $"Cannot read '{origin}'. {error.Message}");
            }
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

        private static Guid ResolveRuntimeAssembly()
        {
            string path = CompilationPipeline.GetAssemblyDefinitionFilePathFromAssemblyName("ECSave.Runtime");
            string reference = AssetDatabase.AssetPathToGUID(path);
            if (!Guid.TryParseExact(reference, "N", out var assemblyGuid))
                throw new InvalidOperationException("The ECSave.Runtime assembly definition was not found.");
            return assemblyGuid;
        }

        private static Func<ulong> MakeTypeKeySource(RandomNumberGenerator random)
        {
            var sample = new byte[sizeof(ulong)];
            return () =>
            {
                random.GetBytes(sample);
                return BinaryPrimitives.ReadUInt64LittleEndian(sample);
            };
        }

        private static List<CurrentSchemaType> ReadScopes(HashSet<string> requested, bool allowEmpty = false,
            Func<Type, bool> includesScope = null)
        {
            var scopes = TypeCache.GetTypesDerivedFrom<SaveScope>()
                .Where(type => !type.IsAbstract && !type.ContainsGenericParameters && (includesScope == null || includesScope(type)) &&
                    (requested.Count == 0 || requested.Contains(type.FullName)))
                .OrderBy(type => type.FullName, StringComparer.Ordinal).ToArray();
            if ((!allowEmpty && scopes.Length == 0) || requested.Any(name => !scopes.Any(type => type.FullName == name)))
                throw new ArgumentException("No SaveScope was found, or a requested SaveScope does not exist.");
            if (scopes.GroupBy(type => type.FullName, StringComparer.Ordinal).Any(group => group.Count() != 1))
                throw new SchemaUpdateException("ECSS016", "SaveScope names must identify a single compiled type.");

            var result = new List<CurrentSchemaType>();
            var typesByName = new Dictionary<string, Type>(StringComparer.Ordinal);
            var reader = new DeclarationReader();
            foreach (Type type in scopes)
            {
                var scope = (SaveScope)ScriptableObject.CreateInstance(type);
                try
                {
                    var declared = scope.BuildForTool(reader);
                    var generated = scope.BuildGeneratedForTool(reader);
                    if (!DeclarationReader.Matches(declared, generated))
                        throw new SchemaUpdateException("ECSS016", $"Generated configuration differs for '{type.FullName}'.");
                    RequireGeneratedSteps(declared, generated);
                    foreach (var registration in declared.Registrations)
                    {
                        string name = RecordTypeName(typesByName, registration.Type);
                        result.Add(ReadComponent(registration, name));
                    }
                    foreach (var identity in declared.IdentityTypes)
                    {
                        string name = RecordTypeName(typesByName, identity);
                        if (UnsafeUtility.SizeOf(identity) > 16)
                            throw new SchemaUpdateException("ECSS010", $"Identity '{name}' exceeds 16 runtime bytes.");
                        result.Add(new CurrentSchemaType(name, "identity", SchemaProbe.Read(identity)));
                    }
                }
                catch (Exception error) when (error is InvalidOperationException or ArgumentException)
                {
                    throw new SchemaUpdateException("ECSS010", $"Cannot inspect SaveScope '{type.FullName}'. {error.Message}");
                }
                finally { UnityEngine.Object.DestroyImmediate(scope); }
            }
            return result;
        }

        private static void RequireGeneratedSteps(SaveDefinition declared, SaveDefinition generated)
        {
            var steps = new HashSet<(Type, Bytes16, Bytes16)>();
            foreach (var step in generated.StepMigrations)
                if (!steps.Add((step.LogicalType, step.From, step.To)))
                    throw new SchemaUpdateException("ECSS015", $"Duplicate generated AddMigration scheduler for '{step.LogicalType.FullName}'.");
            foreach (var registration in declared.Registrations)
            {
                foreach (var migration in registration.Schema.Where(item => item.Kind == SchemaDeclarationKind.Migration))
                {
                    string name = registration.Type.FullName;
                    var before = SchemaUpdate.ReadStepSchema(migration.SourceType, name, "TOld");
                    var after = SchemaUpdate.ReadStepSchema(migration.DestinationType, name, "TNew");
                    if (!steps.Remove((registration.Type, Hash(before), Hash(after))))
                        throw new SchemaUpdateException("ECSS015",
                            $"No scheduler was generated for AddMigration on '{name}'. Rebuild with the current ECSave Source Generator.");
                }
            }
            if (steps.Count != 0)
                throw new SchemaUpdateException("ECSS015", "Generated migration schedulers disagree with the SaveScope declarations.");
        }

        private static Bytes16 Hash(LockSchema schema) =>
            Bytes16.FromBytes(SchemaHashCalculator.Compute(schema.Fields.Select(field => new FieldModel(field.Name, field.Type)).ToArray()));

        private static string RecordTypeName(Dictionary<string, Type> typesByName, Type type)
        {
            string name = SchemaProbe.FullName(type);
            if (typesByName.TryGetValue(name, out var known) && known != type)
                throw new SchemaUpdateException("ECSS010", $"'{name}' identifies more than one registered type.");
            typesByName[name] = type;
            return name;
        }

        private static CurrentSchemaType ReadComponent(TypeRegistrationDefinition registration, string name)
        {
            var (kind, kindInLock) = registration.Kind switch
            {
                RegisteredTypeKind.Component => (TypeKind.Component, "component"),
                RegisteredTypeKind.Buffer => (TypeKind.Buffer, "buffer"),
                RegisteredTypeKind.SharedComponent => (TypeKind.SharedComponent, "sharedComponent"),
                RegisteredTypeKind.ChunkComponent => (TypeKind.ChunkComponent, "chunkComponent"),
                _ => throw new InvalidOperationException($"Unsupported registration kind for '{name}'."),
            };
            var nestedTypes = registration.Schema.Any(declaration => declaration.Kind == SchemaDeclarationKind.RenameType)
                ? new Dictionary<string, Type>(StringComparer.Ordinal)
                : null;
            var schema = SchemaProbe.Read(registration.Type, nestedTypes);
            var layout = KernelRegistry.Resolve(registration.Type).Layout;
            var nameHash = Bytes16.FromBytes(SchemaHashCalculator.ComputeFullNameHash(name));
            var schemaHash = Hash(schema);
            if (layout.FullNameHash != nameHash || layout.SchemaHash != schemaHash || layout.Kind != kind ||
                !layout.Fields.Select(field => (field.Path, field.RuntimeOffset))
                    .SequenceEqual(schema.Fields.Select(field => (field.Name, field.Offset))))
                throw new SchemaUpdateException("ECSS010", $"Generated layout differs from the compiled layout of '{name}'.");
            return new CurrentSchemaType(name, kindInLock, schema, registration.Schema, nestedTypes);
        }

        private static void Publish(LockFile updated, string previous, string path, string outputDirectory, Guid assemblyGuid)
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
