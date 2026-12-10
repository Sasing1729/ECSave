using System;
using System.Linq;
using ECSave.Schema;

namespace ECSave.Editor
{
    internal static class SchemaShow
    {
        internal static void Write(LockFile file, string fullName, Action<string> output)
        {
            var entries = file.Types.Select(type => (Type: type, Status: "Active"))
                .Concat(file.ArchivedTypes.Select(type => (Type: type, Status: "Archived")))
                .Where(entry => fullName == null || entry.Type.FullName == fullName)
                .OrderBy(entry => entry.Type.TypeKey).ThenBy(entry => entry.Type.FullName, StringComparer.Ordinal).ToArray();
            if (entries.Length == 0 && fullName != null)
                throw new ArgumentException($"Logical type '{fullName}' was not found. Run schema show without --type to list the available names.");
            if (entries.Length == 0) output("The lock contains no logical types.");
            foreach (var (type, status) in entries) WriteType(type, status, output);
        }

        internal static void WriteType(LockType type, string status, Action<string> output)
        {
            output($"{type.FullName} [{status}, {type.Kind}] {TypeKeyFormatter.Format(type.TypeKey)}");
            output($"  confirmedVersion: {type.ConfirmedVersion ?? "unconfirmed"}");
            foreach (var schema in type.History) WriteSchema(schema, "History", output);
            WriteSchema(type.Current, "Current", output);
            foreach (var rename in type.TypeRenames) output($"  Type rename: {rename.From}");
            foreach (var rename in type.Renames) output($"  Rename: {rename.From} -> {rename.To}");
            foreach (var value in type.Defaults) output($"  Default: {value.Field} = {value.Value}");
            foreach (var widening in type.Widenings)
                output($"  Widening: {widening.Field} ({widening.FromSchemaHash} -> {widening.ToSchemaHash})");
            foreach (var step in type.Steps)
                output($"  AddMigration: {step.FromSchemaHash} -> {step.ToSchemaHash}");
        }

        private static void WriteSchema(LockSchema schema, string label, Action<string> output)
        {
            output($"  {label}: {schema.SchemaHash}");
            foreach (var field in schema.Fields)
                output(FormattableString.Invariant($"    {field.Name}: {field.Type} @ {field.Offset}"));
        }
    }
}
