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
    internal static class SchemaScopeReader
    {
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

        internal static List<CurrentSchemaType> ReadScopes(HashSet<string> requested, bool allowEmpty = false,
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
    }
}
