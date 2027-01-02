using System;
using System.Collections.Generic;
using System.Linq;
using ECSave.Schema;

namespace ECSave.Editor
{
    internal static class SchemaBaseline
    {
        internal static bool IsInitial(LockFile file) => file.ArchivedTypes.Count == 0 &&
            file.Types.All(type => type.ConfirmedVersion == null && type.History.Count == 0);

        internal static void RequirePreserved(LockFile baseline, LockFile current)
        {
            var active = current.Types.ToDictionary(type => type.TypeKey);
            var archived = current.ArchivedTypes.ToDictionary(type => type.TypeKey);
            foreach (var old in baseline.Types)
                RequireTypePreserved(old, false, active, archived);
            foreach (var old in baseline.ArchivedTypes)
                RequireTypePreserved(old, true, active, archived);
        }

        private static void RequireTypePreserved(LockType old, bool wasArchived, Dictionary<ulong, LockType> active,
            Dictionary<ulong, LockType> archived)
        {
            bool isActive = active.TryGetValue(old.TypeKey, out var updated);
            if (!isActive && !archived.TryGetValue(old.TypeKey, out updated))
                throw new SchemaUpdateException("ECSS002", $"TypeKey {TypeKeyFormatter.Format(old.TypeKey)} for '{old.FullName}' is missing from the lock and archive.");
            if (isActive && wasArchived)
                throw new SchemaUpdateException("ECSS003", $"Archived TypeKey {TypeKeyFormatter.Format(old.TypeKey)} was reused by '{updated.FullName}'.");
            if (updated.Kind != old.Kind || updated.FullName != old.FullName && !updated.TypeRenames.Any(rename => rename.From == old.FullName))
                throw new SchemaUpdateException("ECSS003", $"TypeKey {TypeKeyFormatter.Format(old.TypeKey)} changed its logical type from '{old.FullName}' to '{updated.FullName}'.");
            if (old.ConfirmedVersion != null && updated.ConfirmedVersion != old.ConfirmedVersion)
                throw new SchemaUpdateException("ECSS005", $"The confirmedVersion of '{old.FullName}' must remain '{old.ConfirmedVersion}'.");

            var before = old.History.Append(old.Current).ToArray();
            var after = updated.History.Append(updated.Current).ToArray();
            if (old.Kind == "identity")
            {
                if (old.ConfirmedVersion != null && old.Current.SchemaHash != updated.Current.SchemaHash)
                    throw new SchemaUpdateException("ECSS014", $"The confirmed identity '{old.FullName}' changed its schema.");
            }
            else if (after.Length < before.Length || !before.Select(schema => schema.SchemaHash)
                .SequenceEqual(after.Take(before.Length).Select(schema => schema.SchemaHash)))
                throw new SchemaUpdateException("ECSS007", $"'{old.FullName}' must preserve its committed schema history.");

            if (old.Renames.Any(rename => !updated.Renames.Any(item => item.From == rename.From && item.To == rename.To)) ||
                old.Defaults.Any(value => !updated.Defaults.Any(item => item.Field == value.Field && item.Value == value.Value)) ||
                old.TypeRenames.Any(rename => !updated.TypeRenames.Any(item => item.From == rename.From)) ||
                old.Widenings.Any(w => !updated.Widenings.Any(item => item.FromSchemaHash == w.FromSchemaHash &&
                    item.ToSchemaHash == w.ToSchemaHash && item.Field == w.Field)) ||
                old.Steps.Any(step => !updated.Steps.Any(item => item.FromSchemaHash == step.FromSchemaHash &&
                    item.ToSchemaHash == step.ToSchemaHash)))
                throw new SchemaUpdateException("ECSS007", $"'{old.FullName}' must preserve its committed migration declarations.");
        }

        internal static IEnumerable<string> FindPossibleRenames(LockFile baseline, LockFile current)
        {
            var previous = baseline.Types.ToDictionary(type => type.TypeKey);
            foreach (var type in current.Types.Where(type => type.Kind != "identity"))
            {
                int index = previous.TryGetValue(type.TypeKey, out var oldType) ? oldType.History.Count + 1 : 1;
                var generations = type.History.Append(type.Current).ToArray();
                for (; index < generations.Length; index++)
                {
                    var before = generations[index - 1];
                    var after = generations[index];
                    var removed = before.Fields.Where(field => MigrationPlans.IsAddition(after, before, field.Name));
                    foreach (var field in removed)
                    foreach (var candidate in after.Fields.Where(candidate =>
                        candidate.Type == field.Type && candidate.Offset == field.Offset &&
                        MigrationPlans.IsAddition(before, after, candidate.Name)))
                    {
                        if (type.Renames.Any(rename => rename.From == field.Name && rename.To == candidate.Name)) continue;
                        yield return $"ECSW001 warning: '{field.Name}' may have been renamed to '{candidate.Name}'. [type={type.FullName}] [fix: Verify the change and declare Rename if the existing value should be preserved.]";
                    }
                }
            }
        }
    }
}
