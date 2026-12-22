using System;
using System.Collections.Generic;
using System.IO;

namespace ECSave.Application.Diagnostics
{
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
    internal static class UnregisteredTypeCatalog
    {
        internal const string ResourceName = "ECSave.UnregisteredTypeCatalog";
        private const int FormatVersion = 1;
        private static readonly Lazy<IReadOnlyDictionary<string, bool>> PlayerTypes =
            new Lazy<IReadOnlyDictionary<string, bool>>(ReadEmbeddedCatalog);

        internal static Func<Type, bool?> ClassifyEditorType { private get; set; }

        internal static bool? Classify(Type type)
        {
            if (UnityEngine.Application.isEditor) return ClassifyEditorType?.Invoke(type);
            var catalog = PlayerTypes.Value;
            return catalog.TryGetValue(TypeKey(type), out bool eligible) ? eligible : (bool?)null;
        }

        internal static string TypeKey(Type type)
        {
            if (type.IsArray)
                return TypeKey(type.GetElementType()) + "[" + new string(',', type.GetArrayRank() - 1) + "]";
            if (!type.IsConstructedGenericType) return TypeKey(type.Assembly.GetName().Name, type.FullName);
            var definition = type.GetGenericTypeDefinition();
            var arguments = Array.ConvertAll(type.GetGenericArguments(), TypeKey);
            return TypeKey(definition.Assembly.GetName().Name, definition.FullName) + "[" + string.Join(",", arguments) + "]";
        }

        internal static string TypeKey(string assembly, string name) => assembly + ":" + name;

        internal static void Write(Stream stream, SortedDictionary<string, bool> types)
        {
            using var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true);
            writer.Write(FormatVersion);
            writer.Write(types.Count);
            foreach (var entry in types)
            {
                writer.Write(entry.Key);
                writer.Write(entry.Value);
            }
        }

        internal static IReadOnlyDictionary<string, bool> Read(Stream stream)
        {
            var types = new Dictionary<string, bool>(StringComparer.Ordinal);
            if (stream == null) return types;
            try
            {
                using var reader = new BinaryReader(stream, System.Text.Encoding.UTF8, leaveOpen: true);
                if (reader.ReadInt32() != FormatVersion) return types;
                int count = reader.ReadInt32();
                if (count < 0) return types;
                for (int i = 0; i < count; i++)
                {
                    string key = reader.ReadString();
                    byte eligible = reader.ReadByte();
                    if (key.Length == 0 || eligible > 1 || !types.TryAdd(key, eligible == 1))
                    {
                        types.Clear();
                        break;
                    }
                }
                if (reader.BaseStream.ReadByte() != -1) types.Clear();
            }
            catch (Exception error) when (error is IOException or FormatException or ArgumentException)
            {
                types.Clear();
            }
            return types;
        }

        private static IReadOnlyDictionary<string, bool> ReadEmbeddedCatalog()
        {
            using var stream = typeof(UnregisteredTypeCatalog).Assembly.GetManifestResourceStream(ResourceName);
            return Read(stream);
        }
    }
}
