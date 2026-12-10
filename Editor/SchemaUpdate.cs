using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using ECSave.Model;
using ECSave.Schema;
using Unity.Collections.LowLevel.Unsafe;

namespace ECSave.Editor
{
    internal sealed class SchemaUpdateException : Exception
    {
        internal readonly string DiagnosticId;
        internal readonly int ExitCode;

        internal SchemaUpdateException(string diagnosticId, string message, int exitCode = 1) : base(message)
        {
            DiagnosticId = diagnosticId;
            ExitCode = exitCode;
        }
    }

    internal readonly struct CurrentSchemaType
    {
        internal readonly string Name, Kind;
        internal readonly LockSchema Schema;
        internal readonly IReadOnlyList<SchemaDeclaration> Declarations;
        internal readonly IReadOnlyDictionary<string, Type> NestedTypes;

        internal CurrentSchemaType(string name, string kind, LockSchema schema,
            IReadOnlyList<SchemaDeclaration> declarations = null, IReadOnlyDictionary<string, Type> nestedTypes = null)
        {
            Name = name;
            Kind = kind;
            Schema = schema;
            Declarations = declarations ?? Array.Empty<SchemaDeclaration>();
            NestedTypes = nestedTypes;
        }
    }

    internal static class SchemaUpdate
    {
        internal static void RequireCurrentMatches(LockFile current, IReadOnlyList<CurrentSchemaType> candidates,
            bool allScopes, bool release)
        {
            var registeredTypes = current.Types.ToDictionary(type => type.FullName, StringComparer.Ordinal);
            foreach (var candidate in candidates)
            {
                if (!registeredTypes.TryGetValue(candidate.Name, out var type) || type.Kind != candidate.Kind ||
                    type.Current.SchemaHash != candidate.Schema.SchemaHash)
                    throw new SchemaUpdateException("ECSS010", $"The current schema for '{candidate.Name}' differs from the lock. Run schema update.");
                if (release && type.ConfirmedVersion == null)
                    throw new SchemaUpdateException("ECSS013", $"'{candidate.Name}' is unconfirmed. Run schema confirm for the release SaveScopes.");
            }
            var validated = Update(current, candidates, allScopes,
                () => throw new InvalidOperationException("Validation attempted to allocate a TypeKey."));
            if (validated.ToJson() != current.ToJson())
                throw new SchemaUpdateException("ECSS010", "The registered schema or declarations differ from the lock. Run schema update.");
        }

        internal static LockFile Update(LockFile existing, IEnumerable<CurrentSchemaType> candidates,
            bool allScopes, Func<ulong> random)
        {
            RequireValid(existing);

            var updated = LockFile.Parse(existing.ToJson());
            var known = updated.Types.ToDictionary(type => type.FullName, StringComparer.Ordinal);
            var archived = new HashSet<string>(updated.ArchivedTypes.Select(type => type.FullName), StringComparer.Ordinal);
            var visited = new HashSet<ulong>();
            var byName = candidates.GroupBy(candidate => candidate.Name, StringComparer.Ordinal);
            foreach (var group in byName.OrderBy(group => group.Key, StringComparer.Ordinal))
            {
                var current = group.First();
                if (group.Any(candidate => candidate.Kind != current.Kind ||
                    candidate.Schema.SchemaHash != current.Schema.SchemaHash ||
                    !DeclarationReader.SameSchema(current.Declarations, candidate.Declarations)))
                    throw new SchemaUpdateException("ECSS016", $"SaveScopes disagree on the schema or declarations of '{current.Name}'.");

                var previous = FindPrevious(known, archived, current);
                bool isNew = previous == null;
                if (previous == null)
                {
                    if (current.Declarations.Any(declaration => declaration.Kind == SchemaDeclarationKind.Migration))
                        throw MissingMigrationPredecessor(known, current);
                    previous = updated.AddType(current.Name, current.Kind, current.Schema, random);
                }
                if (!visited.Add(previous.TypeKey))
                    throw new SchemaUpdateException("ECSS009", $"Multiple current types claim the predecessor of '{current.Name}'.", 2);
                if (previous.Kind != current.Kind)
                    throw new SchemaUpdateException("ECSS010", $"'{current.Name}' changed its registration kind.");
                if (current.Kind != "identity") RecordMigrationDeclarations(previous, current, isNew);

                if (previous.Current.SchemaHash != current.Schema.SchemaHash)
                {
                    if (current.Kind == "identity")
                    {
                        if (previous.ConfirmedVersion != null)
                            throw new SchemaUpdateException("ECSS014", $"The confirmed identity '{current.Name}' changed its schema.");
                    }
                    else
                        previous.History.Add(previous.Current);
                }
                if (previous.FullName != current.Name)
                {
                    string oldName = previous.FullName;
                    if (!previous.TypeRenames.Any(rename => rename.From == oldName))
                        previous.TypeRenames.Add(new LockTypeRename(oldName));
                    previous.FullName = current.Name;
                }
                previous.Current = current.Schema;
                if (current.Kind != "identity") RecordSteps(previous, current);
            }

            if (allScopes)
                foreach (var prior in updated.Types.ToArray())
                    if (!visited.Contains(prior.TypeKey)) updated.Archive(prior.TypeKey);
            RequireValid(updated);
            MigrationPlans.Build(updated);
            return updated;
        }

        private static SchemaUpdateException MissingMigrationPredecessor(Dictionary<string, LockType> known,
            in CurrentSchemaType current)
        {
            var matchingNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (var declaration in current.Declarations)
            {
                if (declaration.Kind != SchemaDeclarationKind.Migration || declaration.SourceType?.FullName is not string name ||
                    !known.TryGetValue(name, out var old) || old.Kind != current.Kind) continue;
                if (old.Current.SchemaHash == ReadStepSchema(declaration.SourceType, current.Name, "TOld").SchemaHash)
                    matchingNames.Add(name);
            }

            string action = matchingNames.Count == 1 && !current.Declarations.Any(declaration => declaration.Kind == SchemaDeclarationKind.RenamedFrom)
                ? $"If this is the same saved type, add RenamedFrom(\"{matchingNames.Single()}\") to its registration."
                : "Use the lock from the version that wrote the old saves and verify the previous saved type name.";
            return new SchemaUpdateException("ECSS015", $"No saved type history is linked to '{current.Name}'. {action}");
        }

        private static void RecordMigrationDeclarations(LockType previous, in CurrentSchemaType current, bool isNew)
        {
            var source = previous.Current;
            var destination = current.Schema;
            foreach (var declaration in current.Declarations)
            {
                switch (declaration.Kind)
                {
                    case SchemaDeclarationKind.RenamedFrom:
                    case SchemaDeclarationKind.AllowWidening:
                    case SchemaDeclarationKind.Migration:
                        break;
                    case SchemaDeclarationKind.RenameType:
                        ValidateNestedTypeRename(source, current, declaration, isNew);
                        break;
                    case SchemaDeclarationKind.Rename:
                        if (!isNew) RecordMove(previous, current, declaration.First, declaration.Second);
                        break;
                    case SchemaDeclarationKind.MoveField:
                        if (isNew) break;
                        if (MigrationPlans.IsRename(source, destination, declaration.First, declaration.Second) &&
                            source.Fields.Find(field => field.Name == declaration.First).Type !=
                            destination.Fields.Find(field => field.Name == declaration.Second).Type)
                            throw new SchemaUpdateException("ECSS011",
                                $"MoveField on '{current.Name}' requires the same field type at '{declaration.First}' and '{declaration.Second}'.");
                        RecordMove(previous, current, declaration.First, declaration.Second);
                        break;
                    case SchemaDeclarationKind.Flatten:
                        if (isNew) break;
                        string prefix = declaration.First + ".";
                        var leaves = source.Fields.Where(field => field.Name.StartsWith(prefix, StringComparison.Ordinal)).ToArray();
                        if (leaves.Length == 0 && !previous.Renames.Any(rename => rename.From.StartsWith(prefix, StringComparison.Ordinal)))
                            throw new SchemaUpdateException("ECSS011", $"Flatten source '{current.Name}.{declaration.First}' does not exist.");
                        foreach (var leaf in leaves)
                            RecordMove(previous, current, leaf.Name, leaf.Name.Substring(leaf.Name.LastIndexOf('.') + 1));
                        break;
                    case SchemaDeclarationKind.Default:
                        var field = destination.Fields.Find(candidate => candidate.Name == declaration.First);
                        if (field == null)
                            throw new SchemaUpdateException("ECSS011", $"Default field '{current.Name}.{declaration.First}' does not exist.");
                        string value = MigrationDefaultValue.Format($"{current.Name}.{field.Name}", field.Type, declaration.Value);
                        if (previous.Defaults.Any(item => item.Field == field.Name && item.Value == value) || isNew)
                            break;
                        if (!MigrationPlans.IsAddition(source, destination, field.Name))
                            throw new SchemaUpdateException("ECSS011",
                                $"Default for '{current.Name}.{field.Name}' does not apply to a field added by the current schema transition.");
                        previous.Defaults.Add(new LockDefault(field.Name, value));
                        break;
                    default:
                        if (previous.History.Count != 0 || source.SchemaHash != destination.SchemaHash)
                            throw new SchemaUpdateException("ECSS008",
                                $"'{current.Name}' needs a migration plan for '{declaration.Kind}' ({declaration.First}).");
                        break;
                }
            }
            foreach (var declaration in current.Declarations)
                if (declaration.Kind == SchemaDeclarationKind.AllowWidening)
                    RecordWidening(previous, current, declaration, isNew);
        }

        private static void RecordSteps(LockType type, in CurrentSchemaType current)
        {
            if (type.Steps.Count == 0 && !current.Declarations.Any(item => item.Kind == SchemaDeclarationKind.Migration)) return;
            var generations = type.History.Append(type.Current).ToArray();
            var adjacent = new HashSet<(string From, string To)>();
            for (int index = 1; index < generations.Length; index++)
                if (generations[index - 1].SchemaHash != generations[index].SchemaHash)
                    adjacent.Add((generations[index - 1].SchemaHash, generations[index].SchemaHash));

            var declared = new HashSet<(string From, string To)>();
            foreach (var item in current.Declarations.Where(item => item.Kind == SchemaDeclarationKind.Migration))
            {
                var source = ReadStepSchema(item.SourceType, current.Name, "TOld");
                var destination = ReadStepSchema(item.DestinationType, current.Name, "TNew");
                var step = item.StepType;
                if (step == null || !step.IsValueType || step.ContainsGenericParameters || !UnsafeUtility.IsUnmanaged(step) ||
                    step.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance).Length != 0 ||
                    !typeof(IMigrationStep<,>).MakeGenericType(item.SourceType, item.DestinationType).IsAssignableFrom(step))
                    throw new SchemaUpdateException("ECSS015", $"AddMigration for '{current.Name}' requires a stateless IMigrationStep matching TOld and TNew.");
                var transition = (From: source.SchemaHash, To: destination.SchemaHash);
                if (!adjacent.Contains(transition))
                    throw new SchemaUpdateException("ECSS015",
                        $"AddMigration for '{current.Name}' must match two adjacent schemas. Declared: {transition.From} -> {transition.To}.");
                if (!declared.Add(transition))
                    throw new SchemaUpdateException("ECSS015", $"Multiple AddMigration declarations for '{current.Name}' match {transition.From} -> {transition.To}.");
            }

            foreach (var step in type.Steps)
                if (!declared.Remove((step.FromSchemaHash, step.ToSchemaHash)))
                    throw new SchemaUpdateException("ECSS015",
                        $"Restore the AddMigration declaration for '{current.Name}' ({step.FromSchemaHash} -> {step.ToSchemaHash}).");
            foreach (var (from, to) in declared)
                type.Steps.Add(new LockStep(from, to));
        }

        internal static LockSchema ReadStepSchema(Type type, string registration, string role)
        {
            if (type == null)
                throw new SchemaUpdateException("ECSS015", $"AddMigration for '{registration}' is missing {role}.");
            LockSchema schema;
            try { schema = SchemaProbe.Read(type); }
            catch (Exception error) when (error is InvalidOperationException or ArgumentException or OverflowException)
            {
                throw new SchemaUpdateException("ECSS015", $"AddMigration {role} for '{registration}' has an unsupported schema. {error.Message}");
            }
            if (schema.Fields.Any(field => field.Type == CanonicalName.Entity))
                throw new SchemaUpdateException("ECSS015", $"AddMigration {role} for '{registration}' contains an Entity field.");
            return schema;
        }

        private static void ValidateNestedTypeRename(LockSchema source, in CurrentSchemaType current,
            SchemaDeclaration declaration, bool isNew)
        {
            string path = declaration.First;
            string fieldName = $"{current.Name}.{path}";
            if (current.NestedTypes == null || !current.NestedTypes.TryGetValue(path, out var nestedType))
                throw new SchemaUpdateException("ECSS011", $"RenameType requires a nested type at '{fieldName}'.");
            if (declaration.Second != nestedType.Name && declaration.Second != SchemaProbe.FullName(nestedType))
                throw new SchemaUpdateException("ECSS011",
                    $"RenameType declares '{declaration.Second}' for '{fieldName}'. The actual type is '{SchemaProbe.FullName(nestedType)}'.");

            string prefix = path + ".";
            var after = current.Schema.Fields.Where(field => field.Name.StartsWith(prefix, StringComparison.Ordinal))
                .Select(field => (field.Name, field.Type)).ToArray();
            if (after.Length == 0)
                throw new SchemaUpdateException("ECSS011", $"RenameType requires persisted fields at '{fieldName}'.");
            if (isNew) return;

            var before = source.Fields.Where(field => field.Name.StartsWith(prefix, StringComparison.Ordinal))
                .Select(field => (field.Name, field.Type));
            if (!before.SequenceEqual(after))
                throw new SchemaUpdateException("ECSS011", $"RenameType requires the same persisted fields in the lock and current type at '{fieldName}'.");
        }

        private static void RecordWidening(LockType previous, in CurrentSchemaType current,
            SchemaDeclaration declaration, bool isNew)
        {
            string path = declaration.First;
            string fieldName = $"{current.Name}.{path}";
            if (declaration.SourceType == null || declaration.DestinationType == null ||
                !SchemaProbe.TryReadLeaf(declaration.SourceType, out string sourceType) ||
                !SchemaProbe.TryReadLeaf(declaration.DestinationType, out string destinationType) ||
                !MigrationPlans.SupportsWidening(sourceType, destinationType))
                throw new SchemaUpdateException("ECSS011", $"Widening for '{fieldName}' requires a supported implicit numeric conversion.");

            var source = previous.Current;
            var destination = current.Schema;
            if (!isNew && MatchesWidening(previous, source, destination, path, sourceType, destinationType))
            {
                previous.Widenings.Add(new LockWidening(source.SchemaHash, destination.SchemaHash, path));
                return;
            }

            var generations = previous.History.Append(source).ToArray();
            for (int index = 1; index < generations.Length; index++)
            {
                var before = generations[index - 1];
                var after = generations[index];
                if (previous.Widenings.Any(widening => widening.Field == path &&
                        widening.FromSchemaHash == before.SchemaHash && widening.ToSchemaHash == after.SchemaHash) &&
                    MatchesWidening(previous, before, after, path, sourceType, destinationType))
                    return;
            }
            if (isNew && destination.Fields.Any(field => field.Name == path && field.Type == destinationType))
                return;
            throw new SchemaUpdateException("ECSS011",
                $"Widening for '{fieldName}' does not match a permitted transition from '{sourceType}' to '{destinationType}'.");
        }

        private static bool MatchesWidening(LockType type, LockSchema source, LockSchema destination,
            string path, string sourceType, string destinationType)
        {
            if (!destination.Fields.Any(field => field.Name == path && field.Type == destinationType)) return false;
            var move = type.Renames.Find(rename => rename.To == path &&
                MigrationPlans.IsRename(source, destination, rename.From, rename.To));
            string sourcePath = move?.From ?? path;
            return source.Fields.Any(field => field.Name == sourcePath && field.Type == sourceType);
        }

        private static void RecordMove(LockType previous, in CurrentSchemaType current, string from, string to)
        {
            if (previous.Renames.Any(rename => rename.From == from && rename.To == to)) return;
            if (!MigrationPlans.IsRename(previous.Current, current.Schema, from, to))
                throw new SchemaUpdateException("ECSS011",
                    $"'{current.Name}' cannot apply the declared move from '{from}' to '{to}' to the current schema transition.");
            previous.Renames.Add(new LockRename(from, to));
        }

        internal static void RequireValid(LockFile file)
        {
            var issues = file.Validate();
            if (issues.Count != 0)
            {
                var issue = issues[0];
                string code = issue.Code switch
                {
                    "TypeKeyConflict" => "ECSS001",
                    "StepInvalid" => "ECSS015",
                    _ => "ECSS006",
                };
                throw new SchemaUpdateException(code, issue.ToString());
            }
            foreach (var type in file.Types.Concat(file.ArchivedTypes))
            {
                RequireHash(type.FullName, type.Current);
                foreach (var schema in type.History) RequireHash(type.FullName, schema);
            }
        }

        private static void RequireHash(string typeName, LockSchema schema)
        {
            var hash = SchemaHashCalculator.Compute(schema.Fields.Select(field => new FieldModel(field.Name, field.Type)).ToArray());
            if (!string.Equals(schema.SchemaHash, BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant(), StringComparison.Ordinal))
                throw new SchemaUpdateException("ECSS006", $"The schema hash in the lock does not match its fields for '{typeName}'.");
        }

        private static LockType FindPrevious(Dictionary<string, LockType> known, HashSet<string> archived, in CurrentSchemaType current)
        {
            string[] olderNames = current.Declarations
                .Where(declaration => declaration.Kind == SchemaDeclarationKind.RenamedFrom)
                .Select(declaration => declaration.First).Distinct(StringComparer.Ordinal).ToArray();
            LockType matched = null;
            known.TryGetValue(current.Name, out var direct);
            foreach (string name in olderNames)
            {
                if (name == current.Name || archived.Contains(name))
                    throw new SchemaUpdateException("ECSS009", $"The predecessor '{name}' of '{current.Name}' requires a resolution.", 2);
                if (known.TryGetValue(name, out var former))
                {
                    if (matched != null && matched != former || direct != null && direct != former)
                        throw new SchemaUpdateException("ECSS009", $"The rename of '{current.Name}' identifies more than one logical type.", 2);
                    matched = former;
                }
                else if (direct == null || !direct.TypeRenames.Any(rename => rename.From == name))
                    throw new SchemaUpdateException("ECSS011", $"The rename predecessor '{name}' of '{current.Name}' does not exist in the lock.");
            }
            if (direct == null && archived.Contains(current.Name))
                throw new SchemaUpdateException("ECSS009", $"'{current.Name}' also exists in the archive. Resolve its identity before updating.", 2);
            return direct ?? matched;
        }
    }
}
