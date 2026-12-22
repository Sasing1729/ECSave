using System;
using System.Collections.Generic;
using Mono.Cecil;

namespace ECSave.Editor
{
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
    internal static class UnregisteredTypeEligibility
    {
        private static readonly HashSet<string> ExcludedTypes = new HashSet<string>(StringComparer.Ordinal)
        {
            "Unity.Entities.BlobAssetReference`1",
            "Unity.Entities.ContentManagement.WeakObjectReference`1",
            "Unity.Entities.ContentManagement.WeakObjectSceneReference",
            "Unity.Entities.WeakObjectReference`1",
            "Unity.Entities.Serialization.UntypedWeakReferenceId",
            "Unity.Entities.UnityObjectRef`1",
        };

        internal static bool CanRegister(TypeReference type) => CanRegister(type, null, false);

        private static bool CanRegister(TypeReference type, GenericArguments arguments, bool fixedListElement)
        {
            if (type is GenericParameter parameter)
                return arguments != null && arguments.CanRegister(parameter, fixedListElement);
            if (type.IsArray || type.IsPointer || type.IsByReference || type.IsFunctionPointer) return false;
            if (IsCanonicalPrimitive(type.MetadataType)) return true;
            if (type.MetadataType is MetadataType.IntPtr or MetadataType.UIntPtr or MetadataType.String or MetadataType.Object)
                return false;
            var definition = type.Resolve();
            if (definition == null)
                throw new InvalidOperationException($"Could not resolve field type '{type.FullName}'.");
            if (definition.IsEnum) return true;
            if (definition.FullName == "Unity.Entities.Entity") return !fixedListElement;
            if (IsFixedString(definition.FullName)) return true;
            if (type is GenericInstanceType instance && IsFixedList(definition.FullName))
                return CanRegister(instance.GenericArguments[0], arguments, true);
            if (fixedListElement || !definition.IsValueType || !definition.IsSequentialLayout ||
                definition.PackingSize > 0 || ExcludedTypes.Contains(definition.FullName) ||
                HasAttribute(definition.CustomAttributes, "Unity.Collections.LowLevel.Unsafe.NativeContainerAttribute"))
                return false;

            var fieldArguments = type is GenericInstanceType generic
                ? new GenericArguments(generic, arguments)
                : null;
            foreach (var field in definition.Fields)
                if (!field.IsStatic && !CanRegister(field.FieldType, fieldArguments, false))
                    return false;
            return true;
        }

        private static bool HasAttribute(IEnumerable<CustomAttribute> attributes, string fullName)
        {
            foreach (var attribute in attributes)
                if (attribute.AttributeType.FullName == fullName) return true;
            return false;
        }

        private static bool IsCanonicalPrimitive(MetadataType type) => type switch
        {
            MetadataType.Boolean or MetadataType.Char or MetadataType.SByte or MetadataType.Byte or
            MetadataType.Int16 or MetadataType.UInt16 or MetadataType.Int32 or MetadataType.UInt32 or
            MetadataType.Int64 or MetadataType.UInt64 or MetadataType.Single or MetadataType.Double => true,
            _ => false,
        };

        private static bool IsFixedString(string fullName) => fullName switch
        {
            "Unity.Collections.FixedString32Bytes" or "Unity.Collections.FixedString64Bytes" or
            "Unity.Collections.FixedString128Bytes" or "Unity.Collections.FixedString512Bytes" or
            "Unity.Collections.FixedString4096Bytes" => true,
            _ => false,
        };

        private static bool IsFixedList(string fullName) => fullName switch
        {
            "Unity.Collections.FixedList32Bytes`1" or "Unity.Collections.FixedList64Bytes`1" or
            "Unity.Collections.FixedList128Bytes`1" or "Unity.Collections.FixedList512Bytes`1" or
            "Unity.Collections.FixedList4096Bytes`1" => true,
            _ => false,
        };

        private sealed class GenericArguments
        {
            private readonly GenericInstanceType _instance;
            private readonly GenericArguments _outer;

            internal GenericArguments(GenericInstanceType instance, GenericArguments outer)
            {
                _instance = instance;
                _outer = outer;
            }

            internal bool CanRegister(GenericParameter parameter, bool fixedListElement)
            {
                if (parameter.Type != GenericParameterType.Type || parameter.Position < 0 ||
                    parameter.Position >= _instance.GenericArguments.Count)
                    return false;
                return UnregisteredTypeEligibility.CanRegister(_instance.GenericArguments[parameter.Position], _outer, fixedListElement);
            }
        }
    }
}
