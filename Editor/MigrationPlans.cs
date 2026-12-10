using System;
using System.Collections.Generic;
using System.Linq;
using ECSave.Application.Registry;
using ECSave.Schema;

namespace ECSave.Editor
{
    internal static class MigrationPlans
    {
        private readonly struct FieldRange
        {
            internal readonly string CanonicalType;
            internal readonly ushort Offset, Size;

            internal FieldRange(string canonicalType, int offset, int size)
            {
                CanonicalType = canonicalType;
                Offset = (ushort)offset;
                Size = (ushort)size;
            }
        }

        internal static List<LockMigrationPlan> Build(LockFile file)
        {
            var plans = new List<LockMigrationPlan>();
            int constantBytes = 0;
            var types = file.Types.Select(type => (Type: type, Archived: false))
                .Concat(file.ArchivedTypes.Where(type => type.Widenings.Count != 0 || type.Steps.Count != 0)
                    .Select(type => (Type: type, Archived: true)));
            foreach (var (type, archived) in types.OrderBy(entry => entry.Type.TypeKey))
            {
                if (type.Kind == "identity" || type.History.Count == 0)
                {
                    if (type.Widenings.Count != 0)
                        throw new SchemaUpdateException("ECSS006", $"'{type.FullName}' has widening records without a migration history.");
                    continue;
                }
                var generations = new List<LockSchema>();
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var generation in type.History.Append(type.Current))
                {
                    if (generations.Count != 0 && generations[generations.Count - 1].SchemaHash == generation.SchemaHash)
                        continue;
                    if (!seen.Add(generation.SchemaHash))
                        throw new SchemaUpdateException("ECSS006", $"The schema history of '{type.FullName}' returns to an earlier schema.");
                    generations.Add(generation);
                }
                var renames = type.Renames.ToLookup(rename => FindTransition(type.FullName, generations,
                    $"rename '{rename.From}' to '{rename.To}'", (before, after) => IsRename(before, after, rename.From, rename.To)));
                var defaults = type.Defaults.ToLookup(value => FindTransition(type.FullName, generations,
                    $"default for '{value.Field}'", (before, after) => IsAddition(before, after, value.Field)));
                var transitions = new HashSet<(string, string)>();
                for (int index = 1; index < generations.Count; index++)
                    transitions.Add((generations[index - 1].SchemaHash, generations[index].SchemaHash));
                foreach (var widening in type.Widenings)
                    if (!transitions.Contains((widening.FromSchemaHash, widening.ToSchemaHash)))
                        throw new SchemaUpdateException("ECSS006",
                            $"Widening for '{type.FullName}.{widening.Field}' refers to a missing schema transition.");
                var widenings = type.Widenings.ToLookup(w => (w.FromSchemaHash, w.ToSchemaHash), w => w.Field);
                var steps = new HashSet<(string, string)>();
                foreach (var step in type.Steps)
                    if (!transitions.Contains((step.FromSchemaHash, step.ToSchemaHash)) ||
                        !steps.Add((step.FromSchemaHash, step.ToSchemaHash)))
                        throw new SchemaUpdateException("ECSS015", $"Invalid or duplicate AddMigration transition for '{type.FullName}'.");

                for (int index = 1; index < generations.Count; index++)
                {
                    var previous = generations[index - 1];
                    var current = generations[index];
                    var transition = (previous.SchemaHash, current.SchemaHash);
                    var plan = steps.Contains(transition)
                        ? BuildStep(type, previous, current, renames[index], defaults[index], widenings[transition])
                        : Build(type.TypeKey, type.FullName, previous, current, renames[index], defaults[index], widenings[transition]);
                    if (archived) continue;
                    foreach (var operation in plan.Operations)
                    {
                        if (operation.Constant == null) continue;
                        if (constantBytes > ushort.MaxValue)
                            throw new SchemaUpdateException("ECSS010", "The generated migration constants exceed the addressable range.");
                        constantBytes += operation.Constant.Length;
                    }
                    plans.Add(plan);
                }
            }
            return plans;
        }

        private static LockMigrationPlan BuildStep(LockType type, LockSchema previous, LockSchema current,
            IEnumerable<LockRename> renames, IEnumerable<LockDefault> defaults, IEnumerable<string> widenings)
        {
            var conflicts = renames.Select(rename => $"Rename/MoveField/Flatten '{rename.From}' -> '{rename.To}'")
                .Concat(defaults.Select(value => $"Default '{value.Field}'"))
                .Concat(widenings.Select(path => $"AllowWidening '{path}'")).ToArray();
            if (conflicts.Length != 0)
                throw new SchemaUpdateException("ECSS015",
                    $"AddMigration for '{type.FullName}' conflicts with {string.Join(", ", conflicts)} on {previous.SchemaHash} -> {current.SchemaHash}.");
            if (previous.Fields.Concat(current.Fields).Any(field => field.Type == CanonicalName.Entity))
                throw new SchemaUpdateException("ECSS015", $"AddMigration for '{type.FullName}' contains an Entity field.");
            ReadRanges(type.FullName, previous, out int sourceStride);
            ReadRanges(type.FullName, current, out int destinationStride);
            return LockMigrationPlan.Step(type.TypeKey, Hash(previous), Hash(current), sourceStride, destinationStride);
        }

        internal static bool IsAddition(LockSchema previous, LockSchema current, string path) =>
            !previous.Fields.Any(field => field.Name == path) && current.Fields.Any(field => field.Name == path);

        internal static bool IsRename(LockSchema previous, LockSchema current, string from, string to) =>
            IsAddition(previous, current, to) && IsAddition(current, previous, from);

        internal static bool SupportsWidening(string source, string destination) =>
            LockMigrationOperation.SupportsWidening(FieldCodeFor(source), FieldCodeFor(destination));

        private static FieldCode FieldCodeFor(string canonicalType) => canonicalType switch
        {
            CanonicalName.I8 => FieldCode.I8, CanonicalName.U8 => FieldCode.U8,
            CanonicalName.I16 => FieldCode.I16, CanonicalName.U16 => FieldCode.U16,
            CanonicalName.I32 => FieldCode.I32, CanonicalName.U32 => FieldCode.U32,
            CanonicalName.I64 => FieldCode.I64, CanonicalName.U64 => FieldCode.U64,
            CanonicalName.F32 => FieldCode.F32, CanonicalName.F64 => FieldCode.F64,
            CanonicalName.Char => FieldCode.Char,
            _ => 0,
        };

        private static int FindTransition(string name, IReadOnlyList<LockSchema> generations, string declaration,
            Func<LockSchema, LockSchema, bool> matches)
        {
            var possible = new List<int>();
            for (int index = 1; index < generations.Count; index++)
                if (matches(generations[index - 1], generations[index])) possible.Add(index);
            if (possible.Count == 1) return possible[0];
            if (possible.Count == 0)
                throw new SchemaUpdateException("ECSS011", $"No schema transition matches {declaration} on '{name}'.");
            string candidates = string.Join(", ", possible.Select(index =>
                generations[index - 1].SchemaHash + " -> " + generations[index].SchemaHash));
            throw new SchemaUpdateException("ECSS009", $"Cannot assign {declaration} on '{name}' to one transition. Matches: {candidates}.", 2);
        }

        internal static LockMigrationPlan Build(ulong typeKey, string typeName, LockSchema previous, LockSchema current,
            IEnumerable<LockRename> renames = null, IEnumerable<LockDefault> defaults = null,
            IEnumerable<string> widenings = null)
        {
            var before = ReadRanges(typeName, previous, out int sourceStride);
            var after = ReadRanges(typeName, current, out int destinationStride);
            var renamedSources = new Dictionary<string, string>(StringComparer.Ordinal);
            var usedSources = new HashSet<string>(StringComparer.Ordinal);
            var constants = new Dictionary<string, string>(StringComparer.Ordinal);
            var widenedFields = new HashSet<string>(StringComparer.Ordinal);
            foreach (string field in widenings ?? Array.Empty<string>())
                if (!widenedFields.Add(field))
                    throw new SchemaUpdateException("ECSS006", $"Duplicate widening record for '{typeName}.{field}'.");
            foreach (var rename in renames ?? Array.Empty<LockRename>())
                if (!renamedSources.TryAdd(rename.To, rename.From) || !usedSources.Add(rename.From))
                    throw new SchemaUpdateException("ECSS011", $"Overlapping rename declarations on '{typeName}'.");
            foreach (var value in defaults ?? Array.Empty<LockDefault>())
                if (renamedSources.ContainsKey(value.Field) || !constants.TryAdd(value.Field, value.Value))
                    throw new SchemaUpdateException("ECSS011", $"Overlapping default declarations for '{typeName}.{value.Field}'.");

            var operations = new List<LockMigrationOperation>();
            foreach (var entry in after.OrderBy(entry => entry.Value.Offset))
            {
                var destination = entry.Value;
                string sourcePath = renamedSources.TryGetValue(entry.Key, out var renamed) ? renamed : entry.Key;
                if (widenedFields.Remove(entry.Key))
                {
                    if (!before.TryGetValue(sourcePath, out var widenedSource) ||
                        !SupportsWidening(widenedSource.CanonicalType, destination.CanonicalType))
                        throw new SchemaUpdateException("ECSS006", $"Invalid recorded widening for '{typeName}.{entry.Key}'.");
                    operations.Add(new LockMigrationOperation(widenedSource.Offset, destination.Offset,
                        (byte)FieldCodeFor(widenedSource.CanonicalType), (byte)FieldCodeFor(destination.CanonicalType)));
                    continue;
                }
                if (!before.TryGetValue(sourcePath, out var source))
                {
                    operations.Add(constants.TryGetValue(entry.Key, out string value)
                        ? new LockMigrationOperation(destination.Offset, MigrationDefaultValue.Encode(
                            $"{typeName}.{entry.Key}", destination.CanonicalType, value))
                        : new LockMigrationOperation(0, destination.Offset, destination.Size, fillWithZero: true));
                    continue;
                }
                if (source.CanonicalType != destination.CanonicalType)
                    throw new SchemaUpdateException(renamed != null ? "ECSS011" : "ECSS008",
                        $"'{typeName}.{entry.Key}' changed type and requires a compatible migration declaration.");

                var copy = new LockMigrationOperation(source.Offset, destination.Offset, destination.Size, fillWithZero: false);
                if (operations.Count != 0)
                {
                    int last = operations.Count - 1;
                    var prior = operations[last];
                    if (!prior.FillWithZero && prior.Constant == null && prior.SourceCode == 0 &&
                        prior.SourceOffset + prior.Size == copy.SourceOffset &&
                        prior.DestinationOffset + prior.Size == copy.DestinationOffset)
                    {
                        operations[last] = new LockMigrationOperation(prior.SourceOffset, prior.DestinationOffset,
                            checked((ushort)(prior.Size + copy.Size)), fillWithZero: false);
                        continue;
                    }
                }
                operations.Add(copy);
            }
            if (widenedFields.Count != 0)
                throw new SchemaUpdateException("ECSS006", $"A widening for '{typeName}.{widenedFields.First()}' has no destination.");
            return new LockMigrationPlan(typeKey, Hash(previous), Hash(current), sourceStride, destinationStride, operations.ToArray());
        }

        private static Dictionary<string, FieldRange> ReadRanges(string typeName, LockSchema schema, out int stride)
        {
            var result = new Dictionary<string, FieldRange>(StringComparer.Ordinal);
            stride = 0;
            foreach (var field in schema.Fields)
            {
                if (!CanonicalLayoutSize.TryGetCanonicalSize(field.Type, out int size) || size <= 0 ||
                    size > ushort.MaxValue - stride ||
                    !result.TryAdd(field.Name, new FieldRange(field.Type, stride, size)))
                    throw new SchemaUpdateException("ECSS006", $"Invalid canonical layout for '{typeName}.{field.Name}'.");
                stride += size;
            }
            return result;
        }

        private static FieldModel ToFieldModel(LockField field) => new FieldModel(field.Name, field.Type);

        private static Bytes16 Hash(LockSchema schema) =>
            Bytes16.FromBytes(SchemaHashCalculator.Compute(schema.Fields.Select(ToFieldModel).ToArray()));
    }
}
