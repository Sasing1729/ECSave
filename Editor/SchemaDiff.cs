using System;
using System.Collections.Generic;
using System.Linq;
using ECSave.Model;
using ECSave.Schema;

namespace ECSave.Editor
{
    internal static class SchemaDiff
    {
        internal static bool Write(LockFile baseline, LockFile current, IReadOnlyList<CurrentSchemaType> candidates,
            bool allScopes, Action<string> output, bool preview = false, Action<LockFile> reviewed = null,
            Func<string, IReadOnlyList<string>> otherScopes = null, bool reportFailureInStatus = false)
        {
            var before = baseline.Types.ToDictionary(type => type.FullName, StringComparer.Ordinal);
            var now = current.Types.ToDictionary(type => type.FullName, StringComparer.Ordinal);
            var matchedNames = new HashSet<string>(StringComparer.Ordinal);
            int changedTypes = 0;
            foreach (var group in candidates.GroupBy(candidate => candidate.Name, StringComparer.Ordinal)
                         .OrderBy(group => group.Key, StringComparer.Ordinal))
            {
                var candidate = group.First();
                now.TryGetValue(candidate.Name, out var tracked);
                var old = FindPredecessor(candidate, tracked, before, baseline);
                if (old != null) matchedNames.Add(old.FullName);
                if (preview && old != null && old.FullName == candidate.Name &&
                    old.Kind == candidate.Kind && old.Current.SchemaHash == candidate.Schema.SchemaHash) continue;
                changedTypes++;
                WriteType(candidate, old, tracked, output, preview);
                if (preview && otherScopes != null)
                {
                    var shared = otherScopes(candidate.Name);
                    if (shared.Count != 0) output($"  Also registered by: {string.Join(", ", shared)}");
                }
            }
            if (allScopes)
                foreach (var removed in baseline.Types.Where(type => !matchedNames.Contains(type.FullName)).OrderBy(type => type.TypeKey))
                    output($"Removed: {removed.FullName} {TypeKeyFormatter.Format(removed.TypeKey)} ({Confirmation(removed)})");

            try
            {
                var updated = PlanPreview(current, candidates, allScopes);
                bool declarationsChanged = preview && changedTypes == 0 && updated.ToJson() != current.ToJson();
                if (declarationsChanged)
                    output("The lock will record updated migration declarations.");
                if (preview) WriteLoadImpact(baseline, updated, candidates, output, otherScopes, declarationsChanged);
                output(preview ? "Compatibility: the migration plan can be generated." : "Migration plan: available.");
                reviewed?.Invoke(updated);
                return true;
            }
            catch (SchemaUpdateException error) when (!reportFailureInStatus)
            {
                output(preview ? $"{error.DiagnosticId} · {error.Message}" : $"Migration plan: {error.DiagnosticId} {error.Message}");
                return false;
            }
        }

        internal static LockFile PlanPreview(LockFile current, IReadOnlyList<CurrentSchemaType> candidates, bool allScopes)
        {
            ulong key = 0;
            return SchemaUpdate.Update(current, candidates, allScopes, () => ++key);
        }

        private static void WriteLoadImpact(LockFile baseline, LockFile updated, IReadOnlyList<CurrentSchemaType> candidates,
            Action<string> output, Func<string, IReadOnlyList<string>> otherScopes, bool declarationsChanged)
        {
            foreach (var name in candidates.Select(candidate => candidate.Name).Distinct())
            {
                var current = updated.Types.Find(type => type.FullName == name);
                var previous = baseline.Types.Find(type => type.TypeKey == current.TypeKey);
                if (previous == null || current.Kind == "identity") continue;
                if (previous.Current.SchemaHash == current.Current.SchemaHash)
                {
                    if (declarationsChanged && otherScopes != null)
                    {
                        var shared = otherScopes(name);
                        if (shared.Count != 0) output($"  {name} is also registered by: {string.Join(", ", shared)}");
                    }
                    continue;
                }
                if (current.Steps.Any(step => step.FromSchemaHash == previous.Current.SchemaHash &&
                    step.ToSchemaHash == current.Current.SchemaHash))
                {
                    output($"  Older saves of {name} use your custom migration.");
                    continue;
                }
                foreach (var field in current.Current.Fields.Where(field => previous.Current.Fields.All(old => old.Name != field.Name)))
                {
                    if (current.Renames.Any(rename => rename.To == field.Name &&
                        previous.Current.Fields.Any(old => old.Name == rename.From))) continue;
                    var value = current.Defaults.Find(item => item.Field == field.Name);
                    output($"  Older saves receive {value?.Value ?? ZeroValue(field.Type)} for {name}.{field.Name}.");
                }
            }
        }

        private static string ZeroValue(string type) => type switch
        {
            CanonicalName.Bool => "false",
            CanonicalName.Entity => "Entity.Null",
            CanonicalName.Char => "U+0000",
            _ when type.StartsWith("FixedString:", StringComparison.Ordinal) => "an empty string",
            _ when type.StartsWith("FixedList:", StringComparison.Ordinal) => "an empty list",
            _ when type.StartsWith("fixed:", StringComparison.Ordinal) => "a zero-initialized buffer",
            _ => "0",
        };

        private static LockType FindPredecessor(CurrentSchemaType candidate, LockType tracked,
            Dictionary<string, LockType> before, LockFile baseline)
        {
            if (before.TryGetValue(candidate.Name, out var direct)) return direct;
            foreach (var declaration in candidate.Declarations.Where(item => item.Kind == SchemaDeclarationKind.RenamedFrom))
                if (before.TryGetValue(declaration.First, out var renamed)) return renamed;
            return tracked == null ? null : baseline.Types.Find(type => type.TypeKey == tracked.TypeKey);
        }

        private static void WriteType(CurrentSchemaType candidate, LockType old, LockType tracked, Action<string> output, bool preview)
        {
            if (preview)
                output(old == null ? $"Added: {candidate.Name}" : old.FullName != candidate.Name
                    ? $"Renamed: {old.FullName} → {candidate.Name}" : $"Changed: {candidate.Name}");
            string key = tracked == null ? "unassigned" : TypeKeyFormatter.Format(tracked.TypeKey);
            if (!preview)
            {
                if (old == null) output($"Added: {candidate.Name} {key} ({Confirmation(tracked)})");
                else
                {
                    if (old.FullName != candidate.Name) output($"Renamed: {old.FullName} -> {candidate.Name}");
                    if (tracked != null && tracked.TypeKey != old.TypeKey)
                        output($"TypeKey: {TypeKeyFormatter.Format(old.TypeKey)} -> {key}");
                    if (old.ConfirmedVersion != tracked?.ConfirmedVersion)
                        output($"Confirmation: {Confirmation(old)} -> {Confirmation(tracked)}");
                }
                string previousHash = old == null ? "new" : old.Current.SchemaHash;
                output($"{candidate.Name} {key} ({Confirmation(tracked)}): {previousHash} -> {candidate.Schema.SchemaHash}");
            }
            foreach (var field in candidate.Schema.Fields)
            {
                var former = old?.Current.Fields.Find(item => item.Name == field.Name);
                if (former == null) output($"  Added field: {field.Name} ({field.Type})");
                else if (former.Type != field.Type) output($"  Field type: {field.Name} {former.Type} -> {field.Type}");
            }
            if (old != null)
                foreach (var field in old.Current.Fields.Where(field => candidate.Schema.Fields.All(item => item.Name != field.Name)))
                    output($"  Removed field: {field.Name} ({field.Type})");
            foreach (var declaration in candidate.Declarations)
            {
                var details = new[] { declaration.First, declaration.Second, declaration.SourceType?.Name,
                    declaration.DestinationType?.Name, declaration.StepType?.Name }.Where(value => !string.IsNullOrEmpty(value));
                output($"  Migration declaration: {declaration.Kind} {string.Join(" ", details)}".TrimEnd());
            }
        }

        private static string Confirmation(LockType type) => type?.ConfirmedVersion ?? "unconfirmed";
    }
}
