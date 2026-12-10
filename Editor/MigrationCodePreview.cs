using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using ECSave.Application.Registry;
using ECSave.Registration;
using ECSave.Schema;

namespace ECSave.Editor
{
    internal static class MigrationCodePreview
    {
        internal static string Format(string fullName, IReadOnlyList<LockMigrationPlan> path, LockType type = null)
        {
            var output = new StringBuilder(fullName);
            var pidForms = type == null ? null : type.History.Append(type.Current)
                .Where(schema => schema.Fields.Any(field => field.Type == CanonicalName.Entity ||
                    field.Type.StartsWith("FixedString:", StringComparison.Ordinal) ||
                    field.Type.StartsWith("FixedList:", StringComparison.Ordinal)))
                .Select(schema => schema.SchemaHash).ToHashSet(StringComparer.Ordinal);
            foreach (var plan in path)
            {
                string sourceHash = FormatHash(plan.From);
                string destinationHash = FormatHash(plan.To);
                output.AppendLine().AppendLine().Append(sourceHash).Append(" → ").AppendLine(destinationHash);
                if (plan.RequiresStep)
                {
                    output.Append(GeneratedMigrationSources.Read(fullName, plan.From, plan.To));
                    continue;
                }
                output.AppendLine($"Row size: {plan.SourceStride} → {plan.DestinationStride} bytes");
                if (plan.Operations.Length == 0) output.AppendLine("No values to copy.");
                foreach (var operation in plan.Operations)
                {
                    if (operation.Constant != null)
                        output.AppendLine($"Constant {BitConverter.ToString(operation.Constant)} → +{operation.DestinationOffset}");
                    else if (operation.SourceCode != 0)
                        output.AppendLine($"Widen {(FieldCode)operation.SourceCode} +{operation.SourceOffset} → {(FieldCode)operation.DestinationCode} +{operation.DestinationOffset}");
                    else if (operation.FillWithZero)
                        output.AppendLine($"Zero {operation.Size} bytes → +{operation.DestinationOffset}");
                    else
                        output.AppendLine($"Copy {operation.Size} bytes +{operation.SourceOffset} → +{operation.DestinationOffset}");
                }
                bool usesPidForm = pidForms != null && (pidForms.Contains(sourceHash) || pidForms.Contains(destinationHash));
                output.AppendLine(usesPidForm ? "Generated PidForm migration code" : "Generated migration plan code");
                output.Append(LockDataEmitter.EmitMigrationPlan(in plan));
            }
            return output.ToString();
        }

        internal static string FormatHash(Bytes16 hash) =>
            $"{System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(hash.Low):x16}" +
            $"{System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(hash.High):x16}";
    }
}
