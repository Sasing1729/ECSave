using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using ECSave.Application.Load;
using ECSave.Application.Pipeline;
using ECSave.Application.Registry;
using ECSave.Schema;

namespace ECSave.Editor
{
    internal static class SaveDataInspectionReport
    {
        internal static string FormatVersionDiagnostic(InspectionFormatVersionException error)
        {
            string supported = $"FormatVersion {error.FormatVersion} (supported: {error.OldestSupported}–{error.NewestSupported}).";
            return error.IsNewer
                ? $"Inspection unavailable: {StoredErrorCode.UnsupportedFormat}. {supported} fix: Open the file with a newer ECSave Inspector."
                : $"Version mismatch: {StoredErrorCode.UnsupportedFormat}. {supported} fix: Open or migrate the file with an ECSave version that supports it.";
        }

        internal static string FormatDiagnostic(StoredErrorCode code)
        {
            var (cause, fix) = code switch
            {
                StoredErrorCode.BadMagic => ("The file does not have an ECSave signature.", "Select the binary data written by ECSave."),
                StoredErrorCode.BadChecksum => ("The file checksum does not match.", "Restore an intact backup or regenerate the save."),
                StoredErrorCode.BoundsExceeded => ("The file is truncated or contains data outside its declared bounds.", "Check that storage wrote the entire save; restore a backup if needed."),
                StoredErrorCode.LimitExceeded => ("A size or count exceeds the format limit.", "Check the source build's save sizes and regenerate the save."),
                StoredErrorCode.SectionMalformed => ("A required section is missing, a section is malformed, or a section or TypeKey is duplicated.", "Restore a valid save or regenerate it with the source build."),
                StoredErrorCode.PiDuplicate => ("A persistent ID occurs more than once.", "Inspect identity assignments in the source World and regenerate the save."),
                StoredErrorCode.RefOffsetsMismatch => ("Reference offsets are invalid for the saved layout.", "Check the registered layout in the source build and regenerate the save."),
                StoredErrorCode.RefOutOfRange => ("An entity reference uses an identifier outside the saved entity table.", "Restore an intact backup or regenerate the save."),
                StoredErrorCode.UnsupportedFormat => ("The file format or encoding is unsupported.", "Open the file with an ECSave version that supports its format and compression."),
                StoredErrorCode.FeatureMismatch => ("The file uses an unsupported format feature.", "Open the file with a compatible ECSave build."),
                StoredErrorCode.SchemaNotFound => ("The TypeKey is unregistered in the project lock.", "Use the lock history from the source project or register the missing type and update the lock."),
                StoredErrorCode.MigrationMissing => ("No migration path connects the saved schema to the current schema in the project lock.", "Restore the missing lock history or declare the required migration and run schema update."),
                _ => ("The SaveData could not be validated.", "Check the file and the ECSave version that produced it."),
            };
            return $"{code}. {cause} fix: {fix}";
        }

        internal static (SaveDataInspection Data, string[] Rows, string[] Histories,
            (string Name, string Status, LockMigrationPlan[] Path, LockType Type)[] Migrations, string LockStatus) Inspect(
            Func<Stream> openRead, string lockPath, CancellationToken token)
        {
            var data = SaveDataInspection.Read(openRead, token);
            var types = new Dictionary<ulong, LockType>();
            var plans = new Dictionary<(ulong, Bytes16), LockMigrationPlan>();
            var histories = new Dictionary<ulong, string>();
            var archived = new HashSet<ulong>();
            string lockStatus = "Schema comparison is unverified.";
            bool hasValidLock = false;
            if (File.Exists(lockPath))
            {
                try
                {
                    var file = SchemaProjectFiles.ReadLock(lockPath);
                    SchemaUpdate.RequireValid(file);
                    foreach (var plan in MigrationPlans.Build(file)) plans.Add((plan.TypeKey, plan.From), plan);
                    foreach (var type in file.ArchivedTypes) archived.Add(type.TypeKey);
                    foreach (var type in file.Types.Concat(file.ArchivedTypes))
                        types.Add(type.TypeKey, type);
                    lockStatus = "Compared with the project lock.";
                    hasValidLock = true;
                }
                catch (Exception error) when (error is SchemaUpdateException or ArgumentException or IOException)
                {
                    types.Clear();
                    plans.Clear();
                    archived.Clear();
                    histories.Clear();
                    string diagnostic = error is SchemaUpdateException schemaError ? schemaError.DiagnosticId : "ECSS010";
                    lockStatus = $"Schema comparison is unverified: {diagnostic}. {error.Message} fix: Validate the project lock with schema validate.";
                }
            }
            var rows = new string[data.Sections.Length];
            var details = new string[rows.Length];
            var migrations = new (string, string, LockMigrationPlan[], LockType)[rows.Length];
            for (int index = 0; index < rows.Length; index++)
            {
                token.ThrowIfCancellationRequested();
                var section = data.Sections[index];
                if (section.Kind == nameof(SectionKind.RestoreRequirements))
                {
                    rows[index] = "Full restore required · Use RestoreRegion.All(DeletePolicy.FullRestore)";
                    continue;
                }
                rows[index] = $"{section.Kind} · {section.Count} entries · {section.Length} bytes";
                if (section.TypeKey == 0) continue;
                string key = TypeKeyFormatter.Format(section.TypeKey);
                rows[index] += $" · {key}";
                if (section.Kind == nameof(SectionKind.FilterMatch)) continue;
                rows[index] += $" · {MigrationCodePreview.FormatHash(section.SchemaHash)}";
                if (!types.TryGetValue(section.TypeKey, out var type))
                {
                    rows[index] += hasValidLock ? $" · {StoredErrorCode.SchemaNotFound}" : " · schema unverified";
                    migrations[index] = (key, hasValidLock ? FormatDiagnostic(StoredErrorCode.SchemaNotFound) : lockStatus, null, null);
                    continue;
                }
                rows[index] += $" · {type.FullName} · {type.ConfirmedVersion ?? "unconfirmed"}";
                bool isArchived = archived.Contains(section.TypeKey);
                LockMigrationPlan[] migrationPath = null;
                string status = isArchived ? "Type is archived" : DescribeSchema(section, type, plans, out migrationPath);
                rows[index] += $" · {status}";
                migrations[index] = (type.FullName, status, migrationPath, type);
                if (!histories.TryGetValue(section.TypeKey, out string history))
                {
                    var lines = new List<string>();
                    SchemaShow.WriteType(type, isArchived ? "Archived" : "Active", lines.Add);
                    history = string.Join("\n", lines);
                    histories.Add(section.TypeKey, history);
                }
                details[index] = history;
            }
            return (data, rows, details, migrations, lockStatus);
        }

        private static string DescribeSchema(SaveDataInspection.Section section, LockType type,
            Dictionary<(ulong, Bytes16), LockMigrationPlan> plans, out LockMigrationPlan[] path)
        {
            path = null;
            var hash = section.SchemaHash;
            if (MigrationCodePreview.FormatHash(hash) == type.Current.SchemaHash) return "Schema matches. No migration is needed";
            var steps = new List<LockMigrationPlan>();
            for (int index = 0; index < type.History.Count; index++)
            {
                if (!plans.TryGetValue((section.TypeKey, hash), out var plan)) break;
                steps.Add(plan);
                hash = plan.To;
                if (MigrationCodePreview.FormatHash(hash) == type.Current.SchemaHash)
                {
                    path = steps.ToArray();
                    return "Migration path recorded";
                }
            }
            return FormatDiagnostic(StoredErrorCode.MigrationMissing);
        }
    }
}
