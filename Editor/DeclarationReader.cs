using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using ECSave.Application.Registry;
using ECSave.Model;

namespace ECSave.Editor
{
    internal sealed class DeclarationReader : IMemberNameReader
    {
        public string ReadMemberPath(LambdaExpression expression)
        {
            Expression current = expression.Body;
            var members = new Stack<string>();
            while (current is MemberExpression member)
            {
                members.Push(member.Member.Name);
                current = member.Expression;
            }
            if (members.Count == 0 || expression.Parameters.Count != 1 || current != expression.Parameters[0])
                throw new ArgumentException("Expected a member path rooted in the selector parameter.", nameof(expression));
            return string.Join(".", members);
        }

        internal static bool Matches(SaveDefinition left, SaveDefinition right)
        {
            if (left.GameDataVersion != right.GameDataVersion || left.LogWarnings != right.LogWarnings ||
                left.LogFailures != right.LogFailures || !SameSettings(left.RuntimeSettings, right.RuntimeSettings) ||
                !left.IdentityTypes.SequenceEqual(right.IdentityTypes) ||
                !left.IgnoredUnregisteredTypes.SequenceEqual(right.IgnoredUnregisteredTypes) ||
                !left.EntityReferences.SequenceEqual(right.EntityReferences) ||
                left.EntitySelections.Count != right.EntitySelections.Count ||
                left.Registrations.Count != right.Registrations.Count)
                return false;

            for (int i = 0; i < left.EntitySelections.Count; i++)
                if (!SameMatch(left.EntitySelections[i], right.EntitySelections[i])) return false;
            for (int i = 0; i < left.Registrations.Count; i++)
            {
                var a = left.Registrations[i];
                var b = right.Registrations[i];
                if (a.Type != b.Type || a.Kind != b.Kind || a.DoNotTrack != b.DoNotTrack ||
                    a.CollectDestroyedPersistentIds != b.CollectDestroyedPersistentIds ||
                    !SameMatch(a.Match, b.Match) || !SameSchema(a.Schema, b.Schema))
                    return false;
            }
            return true;
        }

        internal static bool SameSchema(IReadOnlyList<SchemaDeclaration> left, IReadOnlyList<SchemaDeclaration> right)
        {
            if (left.Count != right.Count) return false;
            for (int i = 0; i < left.Count; i++)
            {
                var a = left[i];
                var b = right[i];
                if (a.Kind != b.Kind || a.First != b.First || a.Second != b.Second ||
                    a.SourceType != b.SourceType || a.DestinationType != b.DestinationType ||
                    a.StepType != b.StepType || !Equals(a.Value, b.Value)) return false;
            }
            return true;
        }

        private static bool SameMatch(EntityMatch left, EntityMatch right) =>
            left.AllTypes.SequenceEqual(right.AllTypes) &&
            left.AnyTypes.SequenceEqual(right.AnyTypes) &&
            left.NoneTypes.SequenceEqual(right.NoneTypes);

        private static bool SameSettings(in SaveRuntimeSettings left, in SaveRuntimeSettings right)
        {
            if (left.CompressionEnabled != right.CompressionEnabled || left.FailOnCapacityExceeded != right.FailOnCapacityExceeded ||
                left.CapacityWarnAt != right.CapacityWarnAt || left.CapacityLimit != right.CapacityLimit ||
                left.IdAllocation != right.IdAllocation || left.AllocationValue != right.AllocationValue)
                return false;
            var a = left.BaseSource;
            var b = right.BaseSource;
            if (a == null || b == null) return a == b;
            return a.Validation == b.Validation && a.ValidateRestoreMode == b.ValidateRestoreMode &&
                a.RestoreModes.Count == b.RestoreModes.Count && a.RestoreModes.All(item =>
                    b.RestoreModes.TryGetValue(item.Key, out var mode) && item.Value == mode);
        }
    }
}
