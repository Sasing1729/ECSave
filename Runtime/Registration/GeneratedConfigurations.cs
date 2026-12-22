using System;
using System.Collections.Generic;
using ECSave.Model;

namespace ECSave.Registration
{
    /// <summary>Stores the generated registration callback for each SaveScope type.</summary>
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
    public static class GeneratedConfigurations
    {
        private static readonly object Gate = new object();
        private static readonly Dictionary<Type, Action<IGeneratedDefinitionBuilder>> Configurations =
            new Dictionary<Type, Action<IGeneratedDefinitionBuilder>>();

        /// <summary>Registers the generated configuration for a SaveScope type.</summary>
        public static void Register<TScope>(Action<IGeneratedDefinitionBuilder> configure)
        {
            if (configure == null) throw new ArgumentNullException(nameof(configure));

            var scopeType = typeof(TScope);
            lock (Gate)
            {
                if (Configurations.TryGetValue(scopeType, out var existing))
                {
                    if (existing.Equals(configure)) return;
                    throw new InvalidOperationException(
                        $"A different generated configuration is already registered for '{scopeType.FullName}'.");
                }

                Configurations.Add(scopeType, configure);
            }
        }

        internal static bool TryGet(Type scopeType, out Action<IGeneratedDefinitionBuilder> configure)
        {
            if (scopeType == null) throw new ArgumentNullException(nameof(scopeType));
            lock (Gate) return Configurations.TryGetValue(scopeType, out configure);
        }
    }

#if UNITY_EDITOR
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
    public static class GeneratedMigrationSources
    {
        private static readonly object Gate = new object();
        private static readonly Dictionary<(string TypeName, Bytes16 From, Bytes16 To), string> Sources = new();

        public static void Register(string typeName, GeneratedCodec.LayoutHash from, GeneratedCodec.LayoutHash to, string source) =>
            Register(typeName, from.Value, to.Value, source);

        internal static void Register(string typeName, Bytes16 from, Bytes16 to, string source)
        {
            var key = (typeName, from, to);
            lock (Gate)
            {
                if (!Sources.TryAdd(key, source) && Sources[key] != source)
                    Sources[key] = null;
            }
        }

        internal static string Read(string typeName, Bytes16 from, Bytes16 to)
        {
            lock (Gate)
            {
                if (!Sources.TryGetValue((typeName, from, to), out var source))
                    return "Generated source is unavailable. Rebuild with the current ECSave Source Generator.";
                return source ?? "More than one generated source matches this transition. Validate the SaveScope declarations.";
            }
        }
    }
#endif
}
