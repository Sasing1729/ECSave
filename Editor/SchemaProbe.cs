using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using ECSave.Schema;
using Unity.Collections.LowLevel.Unsafe;

namespace ECSave.Editor
{
    internal static class SchemaProbe
    {
        internal static LockSchema Read(Type type, Dictionary<string, Type> nestedTypes = null)
        {
            var fields = new List<LockField>();
            ReadFields(type, "", 0, fields, nestedTypes);
            var hash = SchemaHashCalculator.Compute(fields.Select(field => new FieldModel(field.Name, field.Type)).ToArray());
            var schema = new LockSchema(BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant());
            schema.Fields.AddRange(fields);
            return schema;
        }

        private static void ReadFields(Type type, string path, int offset, List<LockField> fields,
            Dictionary<string, Type> nestedTypes)
        {
            if (TryReadLeaf(type, out string canonical))
            {
                fields.Add(new LockField(path, canonical, offset));
                return;
            }

            if (!type.IsValueType || type.IsPrimitive || !type.IsLayoutSequential ||
                type == typeof(IntPtr) || type == typeof(UIntPtr) || type == typeof(decimal) ||
                IsFixedContainer(type) || !UnsafeUtility.IsUnmanaged(type))
                throw new InvalidOperationException($"Unsupported schema field '{path}' of type '{type}'.");

            if (path.Length != 0) nestedTypes?.Add(path, type);

            foreach (var field in type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                         .OrderBy(field => field.MetadataToken))
            {
                string name = field.Name;
                const string backingSuffix = ">k__BackingField";
                if (name.StartsWith("<", StringComparison.Ordinal) && name.EndsWith(backingSuffix, StringComparison.Ordinal))
                    name = name.Substring(1, name.Length - backingSuffix.Length - 1);
                string fieldPath = path.Length == 0 ? name : path + "." + name;
                int fieldOffset = checked(offset + UnsafeUtility.GetFieldOffset(field));
                var fixedBuffer = field.GetCustomAttribute<FixedBufferAttribute>();
                if (fixedBuffer == null)
                    ReadFields(field.FieldType, fieldPath, fieldOffset, fields, nestedTypes);
                else if (TryReadLeaf(fixedBuffer.ElementType, out var element))
                    fields.Add(new LockField(fieldPath, CanonicalName.Fixed(element, fixedBuffer.Length), fieldOffset));
                else throw new InvalidOperationException($"Unsupported fixed buffer element in '{fieldPath}'.");
            }
        }

        internal static bool TryReadLeaf(Type type, out string canonical)
        {
            if (type.IsEnum)
            {
                bool known = TryReadLeaf(Enum.GetUnderlyingType(type), out string underlying);
                canonical = known ? CanonicalName.Enum(underlying) : null;
                return known;
            }

            canonical = Type.GetTypeCode(type) switch
            {
                TypeCode.Boolean => CanonicalName.Bool, TypeCode.Byte => CanonicalName.U8,
                TypeCode.SByte => CanonicalName.I8, TypeCode.UInt16 => CanonicalName.U16,
                TypeCode.Int16 => CanonicalName.I16, TypeCode.UInt32 => CanonicalName.U32,
                TypeCode.Int32 => CanonicalName.I32, TypeCode.UInt64 => CanonicalName.U64,
                TypeCode.Int64 => CanonicalName.I64, TypeCode.Single => CanonicalName.F32,
                TypeCode.Double => CanonicalName.F64, TypeCode.Char => CanonicalName.Char,
                _ => type.FullName == "Unity.Entities.Entity" ? CanonicalName.Entity : null,
            };
            if (canonical != null) return true;
            if (!IsFixedContainer(type) || !TryReadSize(type.Name, out int bytes)) return false;

            if (type.Name.StartsWith("FixedString", StringComparison.Ordinal) && !type.IsGenericType)
                canonical = CanonicalName.FixedString(bytes);
            else if (type.IsGenericType && type.Name.StartsWith("FixedList", StringComparison.Ordinal) &&
                TryReadLeaf(type.GetGenericArguments()[0], out string element) &&
                !element.EndsWith(CanonicalName.Entity, StringComparison.Ordinal))
                canonical = CanonicalName.FixedList(bytes, element);
            return canonical != null;
        }

        private static bool IsFixedContainer(Type type) => type.Namespace == "Unity.Collections" &&
            (type.Name.StartsWith("FixedString", StringComparison.Ordinal) ||
                type.Name.StartsWith("FixedList", StringComparison.Ordinal));

        private static bool TryReadSize(string name, out int size)
        {
            size = 0;
            int start = name.StartsWith("FixedString", StringComparison.Ordinal) ? "FixedString".Length : "FixedList".Length;
            int end = name.IndexOf("Bytes", start, StringComparison.Ordinal);
            return end > start && int.TryParse(name.Substring(start, end - start), out size) && size > 0;
        }

        internal static string FullName(Type type)
        {
            string alias = type.IsEnum ? null : Type.GetTypeCode(type) switch
            {
                TypeCode.Boolean => "bool", TypeCode.Byte => "byte", TypeCode.SByte => "sbyte",
                TypeCode.Int16 => "short", TypeCode.UInt16 => "ushort", TypeCode.Int32 => "int",
                TypeCode.UInt32 => "uint", TypeCode.Int64 => "long", TypeCode.UInt64 => "ulong",
                TypeCode.Single => "float", TypeCode.Double => "double", TypeCode.Char => "char",
                TypeCode.Decimal => "decimal", _ => null,
            };
            if (alias != null) return alias;
            if (!type.IsGenericType) return (type.FullName ?? type.Name).Replace('+', '.');
            return FormatGeneric(type, type.GetGenericArguments());
        }

        private static string FormatGeneric(Type type, Type[] arguments)
        {
            string prefix = type.IsNested ? FormatGeneric(type.DeclaringType, arguments) + "." :
                string.IsNullOrEmpty(type.Namespace) ? "" : type.Namespace + ".";
            int firstArgument = type.IsNested ? type.DeclaringType.GetGenericArguments().Length : 0;
            int arity = type.GetGenericArguments().Length - firstArgument;
            string name = type.Name.Split('\u0060')[0];
            return arity == 0 ? prefix + name : prefix + name + "<" +
                string.Join(", ", arguments.Skip(firstArgument).Take(arity).Select(FullName)) + ">";
        }
    }
}
