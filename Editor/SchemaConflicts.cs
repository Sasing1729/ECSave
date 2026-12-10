using System;
using System.Linq;
using System.Text.RegularExpressions;
using ECSave.Schema;

namespace ECSave.Editor
{
    internal static class SchemaConflicts
    {
        internal static void ResolveUnambiguous(LockFile file, LockFile baseline, Func<ulong> random)
        {
            var duplicates = file.Types.Concat(file.ArchivedTypes).GroupBy(type => type.TypeKey)
                .Where(group => group.Count() > 1).OrderBy(group => group.Key).Select(group => group.ToArray()).ToArray();
            foreach (var group in duplicates)
            {
                var protectedTypes = group.Where(type => type.ConfirmedVersion != null || file.ArchivedTypes.Contains(type)).ToArray();
                var prior = baseline.Types.Concat(baseline.ArchivedTypes).SingleOrDefault(type => type.TypeKey == group[0].TypeKey);
                var known = prior == null ? Array.Empty<LockType>() : group.Where(type => SameLogicalType(prior, type)).ToArray();
                var keep = known.Length == 1 ? known[0] : prior == null && protectedTypes.Length == 1 ? protectedTypes[0] : null;
                if (keep == null) throw MustResolve(group, "No unique TypeKey owner can be established.");
                Reassign(file, group, keep, random);
            }
        }

        internal static void ResolveTypeKey(LockFile file, LockFile baseline, ulong key, string keepName, Func<ulong> random)
        {
            var group = file.Types.Concat(file.ArchivedTypes).Where(type => type.TypeKey == key).ToArray();
            if (group.Length < 2)
                throw new ArgumentException($"TypeKey {TypeKeyFormatter.Format(key)} has no collision.");
            var matches = group.Where(type => type.FullName == keepName).ToArray();
            if (matches.Length != 1)
                throw MustResolve(group, $"'{keepName}' does not identify exactly one owner of the conflicting key.");
            var keep = matches[0];
            var prior = baseline.Types.Concat(baseline.ArchivedTypes).SingleOrDefault(type => type.TypeKey == key);
            if (prior != null && !SameLogicalType(prior, keep))
                throw MustResolve(group, $"Committed history identifies '{prior.FullName}' as the owner.");
            Reassign(file, group, keep, random);
        }

        internal static void ResolveConfirmation(LockFile file, LockFile ancestor, LockFile first, LockFile second,
            ulong key, string version)
        {
            var current = FindType(file, key);
            var left = FindType(first, key);
            var right = FindType(second, key);
            if (current == null || left?.ConfirmedVersion == null || right?.ConfirmedVersion == null ||
                left.ConfirmedVersion == right.ConfirmedVersion ||
                !SameLogicalType(left, current) || !SameLogicalType(right, current))
                throw new SchemaUpdateException("ECSS004", $"No confirmedVersion conflict can be verified for {TypeKeyFormatter.Format(key)}.", 2);
            if (version != left.ConfirmedVersion && version != right.ConfirmedVersion)
                throw new ArgumentException($"Select one of the conflicting confirmedVersion values: '{left.ConfirmedVersion}', '{right.ConfirmedVersion}'.");
            string committed = FindType(ancestor, key)?.ConfirmedVersion;
            if (committed != null && committed != version)
                throw new SchemaUpdateException("ECSS005", $"The common history already confirmed '{current.FullName}' at '{committed}'.", 2);
            current.ConfirmedVersion = version;
        }

        internal static LockFile ReadConfirmationConflict(string source, ulong key)
        {
            const string conflict = @"(?ms)^<{7,}[^\n]*\n(?<first>.*?)(?:^\|{7,}[^\n]*\n.*?)?^={7,}[^\n]*\n(?<second>.*?)^>{7,}[^\n]*(?:\n|\z)";
            var matches = Regex.Matches(source, conflict);
            if (matches.Count == 0) return LockFile.Parse(source);
            if (matches.Count != 1)
                throw new SchemaUpdateException("ECSS004", "Resolve the other lock merge conflicts before selecting a confirmedVersion.", 2);
            Match match = matches[0];
            string before = source.Substring(0, match.Index);
            string after = source.Substring(match.Index + match.Length);
            var left = LockFile.Parse(before + match.Groups["first"].Value + after);
            var right = LockFile.Parse(before + match.Groups["second"].Value + after);
            var leftType = FindType(left, key);
            var rightType = FindType(right, key);
            if (leftType == null || rightType == null || leftType.ConfirmedVersion == rightType.ConfirmedVersion)
                throw new SchemaUpdateException("ECSS004", "The working lock conflict does not identify the selected confirmedVersion.", 2);
            leftType.ConfirmedVersion = rightType.ConfirmedVersion;
            if (left.ToJson() != right.ToJson())
                throw new SchemaUpdateException("ECSS004", "Resolve the other lock merge changes before selecting a confirmedVersion.", 2);
            return left;
        }

        private static LockType FindType(LockFile file, ulong key) =>
            file.Types.Concat(file.ArchivedTypes).SingleOrDefault(type => type.TypeKey == key);

        private static void Reassign(LockFile file, LockType[] group, LockType keep, Func<ulong> random)
        {
            var displaced = group.Where(type => type != keep).OrderBy(type => type.FullName, StringComparer.Ordinal).ToArray();
            if (displaced.Any(type => type.ConfirmedVersion != null || file.ArchivedTypes.Contains(type)))
                throw MustResolve(group, "A confirmed or archived TypeKey would be reassigned.");
            foreach (var type in displaced) type.TypeKey = file.AllocateTypeKey(random);
        }

        private static bool SameLogicalType(LockType before, LockType after) => before.Kind == after.Kind &&
            (before.FullName == after.FullName || after.TypeRenames.Any(rename => rename.From == before.FullName));

        private static SchemaUpdateException MustResolve(LockType[] group, string reason)
        {
            string names = string.Join(", ", group.Select(type => type.FullName).OrderBy(name => name, StringComparer.Ordinal));
            return new SchemaUpdateException("ECSS009",
                $"{TypeKeyFormatter.Format(group[0].TypeKey)} is shared by {names}. {reason} Review the owners with schema resolve --dry-run.", 2);
        }
    }
}
