using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ECSave.Application.Diagnostics;
using Mono.Cecil;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;

namespace ECSave.Editor
{
    [InitializeOnLoad]
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
    internal static class EditorUnregisteredTypeCatalog
    {
        private static readonly Dictionary<Type, bool?> Eligibility = new Dictionary<Type, bool?>();

        static EditorUnregisteredTypeCatalog() => UnregisteredTypeCatalog.ClassifyEditorType = Classify;

        private static bool? Classify(Type type)
        {
            if (Eligibility.TryGetValue(type, out var eligibility)) return eligibility;
            try
            {
                string path = type.Assembly.GetLoadedAssemblyPath();
                using var resolver = UnregisteredTypeCatalogBuild.CreateResolver(
                    UnityEngine.Assemblies.CurrentAssemblies.GetLoadedAssemblies().Where(assembly => !assembly.IsDynamic)
                        .Select(assembly => assembly.GetLoadedAssemblyPath()));
                using var assembly = AssemblyDefinition.ReadAssembly(path,
                    new ReaderParameters { AssemblyResolver = resolver, InMemory = true });
                eligibility = UnregisteredTypeEligibility.CanRegister(assembly.MainModule.ImportReference(type));
            }
            catch (Exception error) when (UnregisteredTypeCatalogBuild.IsMetadataFailure(error)) { eligibility = null; }
            Eligibility.Add(type, eligibility);
            return eligibility;
        }
    }

    internal sealed class UnregisteredTypeCatalogBuild : IPostBuildPlayerScriptDLLs
    {
        public int callbackOrder => 0;

        public void OnPostBuildPlayerScriptDLLs(BuildReport report)
        {
            bool development = (report.summary.options & BuildOptions.Development) != 0;
            var paths = report.GetFiles().Select(file => file.path)
                .Where(path => path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) && File.Exists(path)).ToArray();
            try { UpdateCatalog(paths, development); }
            catch (Exception error) when (IsMetadataFailure(error))
            {
                Debug.LogWarning($"ECSave could not prepare the {(development ? "development" : "release")} Player type catalog. {error.Message}");
            }
        }

        internal static void UpdateCatalog(IReadOnlyList<string> paths, bool development)
        {
            var runtime = paths.FirstOrDefault(path => Path.GetFileName(path) == "ECSave.Runtime.dll");
            if (runtime == null)
            {
                if (!development) return;
                throw new InvalidOperationException("The build did not report ECSave.Runtime.dll.");
            }

            string temporary = runtime + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var resolver = CreateResolver(paths))
                {
                    var parameters = new ReaderParameters { AssemblyResolver = resolver, InMemory = true };
                    using var target = AssemblyDefinition.ReadAssembly(runtime, parameters);
                    var resources = target.MainModule.Resources;
                    bool removed = false;
                    for (int index = resources.Count - 1; index >= 0; index--)
                        if (resources[index].Name == UnregisteredTypeCatalog.ResourceName)
                        {
                            resources.RemoveAt(index);
                            removed = true;
                        }
                    if (development)
                    {
                        using var data = new MemoryStream();
                        UnregisteredTypeCatalog.Write(data, BuildCatalog(paths, parameters));
                        resources.Add(new EmbeddedResource(UnregisteredTypeCatalog.ResourceName, ManifestResourceAttributes.Private, data.ToArray()));
                    }
                    if (!development && !removed) return;
                    target.Write(temporary);
                }
                ReplaceBuildAssembly(temporary, runtime);
            }
            finally { File.Delete(temporary); }
        }

        internal static void ReplaceBuildAssembly(string staged, string runtime,
            Action<string, string, string> replace = null)
        {
            var attributes = File.GetAttributes(runtime);
            bool readOnly = (attributes & FileAttributes.ReadOnly) != 0;
            if (readOnly)
                File.SetAttributes(runtime, attributes & ~FileAttributes.ReadOnly);
            try
            {
                AtomicFileReplacement.Replace(staged, runtime, replace);
            }
            finally
            {
                if (readOnly && File.Exists(runtime))
                    File.SetAttributes(runtime, attributes);
            }
        }

        private static SortedDictionary<string, bool> BuildCatalog(IReadOnlyList<string> paths, ReaderParameters parameters)
        {
            var types = new SortedDictionary<string, bool>(StringComparer.Ordinal);
            foreach (string path in paths)
            {
                try
                {
                    using var assembly = AssemblyDefinition.ReadAssembly(path, parameters);
                    foreach (var type in assembly.MainModule.GetTypes())
                        if (type.IsValueType && !type.IsEnum && !type.HasGenericParameters)
                            AddComponent(types, type);
                    foreach (var attribute in assembly.CustomAttributes)
                        if (attribute.AttributeType.FullName == "Unity.Entities.RegisterGenericComponentTypeAttribute" &&
                            attribute.ConstructorArguments[0].Value is TypeReference type)
                            AddComponent(types, type);
                }
                catch (Exception error) when (IsMetadataFailure(error)) { }
            }

            return types;
        }

        private static void AddComponent(SortedDictionary<string, bool> catalog, TypeReference type)
        {
            try
            {
                var definition = type.Resolve();
                if (definition == null || !definition.Interfaces.Any(implementation => IsComponentInterface(implementation.InterfaceType)))
                    return;
                catalog[TypeKey(type)] = UnregisteredTypeEligibility.CanRegister(type);
            }
            catch (Exception error) when (IsMetadataFailure(error)) { }
        }

        private static bool IsComponentInterface(TypeReference type)
        {
            switch (type.FullName)
            {
                case "Unity.Entities.IComponentData":
                case "Unity.Entities.IBufferElementData":
                case "Unity.Entities.ISharedComponentData":
                    return true;
            }
            return type.Resolve()?.Interfaces.Any(implementation => IsComponentInterface(implementation.InterfaceType)) == true;
        }

        private static string TypeKey(TypeReference type)
        {
            if (type is ArrayType array)
                return TypeKey(array.ElementType) + "[" + new string(',', array.Rank - 1) + "]";
            if (type is GenericInstanceType generic)
                return TypeKey(generic.ElementType) + "[" + string.Join(",", generic.GenericArguments.Select(TypeKey)) + "]";
            return UnregisteredTypeCatalog.TypeKey(type.Resolve().Module.Assembly.Name.Name, type.FullName.Replace('/', '+'));
        }

        internal static DefaultAssemblyResolver CreateResolver(IEnumerable<string> paths)
        {
            var resolver = new DefaultAssemblyResolver();
            foreach (string directory in paths.Where(path => !string.IsNullOrEmpty(path)).Select(Path.GetDirectoryName).Distinct())
                if (!string.IsNullOrEmpty(directory)) resolver.AddSearchDirectory(directory);
            return resolver;
        }

        internal static bool IsMetadataFailure(Exception error) =>
            error is IOException or UnauthorizedAccessException or BadImageFormatException or
                AssemblyResolutionException or ResolutionException or ArgumentException or InvalidOperationException or NotSupportedException;
    }
}
