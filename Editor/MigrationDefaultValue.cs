using System;
using System.Globalization;
using ECSave.Schema;

namespace ECSave.Editor
{
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
    internal static class MigrationDefaultValue
    {
        private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

        internal static string Format(string field, string canonicalType, object value)
        {
            if (value == null || !SchemaProbe.TryReadLeaf(value.GetType(), out string actual) || actual != canonicalType)
                throw new SchemaUpdateException("ECSS011", $"Default for '{field}' must use the field's canonical type '{canonicalType}'.");
            if (value.GetType().IsEnum) value = Convert.ChangeType(value, Enum.GetUnderlyingType(value.GetType()), Invariant);
            string text = value switch
            {
                bool boolean => boolean ? "true" : "false",
                char character => ((ushort)character).ToString(Invariant),
                float single => BitConverter.SingleToInt32Bits(single) == int.MinValue ? "-0" : single.ToString("R", Invariant),
                double number => BitConverter.DoubleToInt64Bits(number) == long.MinValue ? "-0" : number.ToString("R", Invariant),
                _ => Convert.ToString(value, Invariant),
            };
            Encode(field, canonicalType, text);
            return text;
        }

        internal static byte[] Encode(string field, string canonicalType, string text)
        {
            string type = canonicalType.StartsWith("enum:", StringComparison.Ordinal) ? canonicalType.Substring(5) : canonicalType;
            try
            {
                byte[] bytes = type switch
                {
                    CanonicalName.Bool => new[] { bool.Parse(text) ? (byte)1 : (byte)0 },
                    CanonicalName.I8 => new[] { unchecked((byte)sbyte.Parse(text, Invariant)) },
                    CanonicalName.U8 => new[] { byte.Parse(text, Invariant) },
                    CanonicalName.I16 => BitConverter.GetBytes(short.Parse(text, Invariant)),
                    CanonicalName.U16 or CanonicalName.Char => BitConverter.GetBytes(ushort.Parse(text, Invariant)),
                    CanonicalName.I32 => BitConverter.GetBytes(int.Parse(text, Invariant)),
                    CanonicalName.U32 => BitConverter.GetBytes(uint.Parse(text, Invariant)),
                    CanonicalName.I64 => BitConverter.GetBytes(long.Parse(text, Invariant)),
                    CanonicalName.U64 => BitConverter.GetBytes(ulong.Parse(text, Invariant)),
                    CanonicalName.F32 => BitConverter.GetBytes(text == "-0" ? BitConverter.Int32BitsToSingle(int.MinValue) : float.Parse(text, Invariant)),
                    CanonicalName.F64 => BitConverter.GetBytes(text == "-0" ? BitConverter.Int64BitsToDouble(long.MinValue) : double.Parse(text, Invariant)),
                    _ => throw new SchemaUpdateException("ECSS008", $"Default for '{field}' cannot be encoded as '{canonicalType}'."),
                };
                if (!BitConverter.IsLittleEndian) Array.Reverse(bytes);
                return bytes;
            }
            catch (Exception error) when (error is FormatException or OverflowException)
            {
                throw new SchemaUpdateException("ECSS011", $"Default value '{text}' is invalid for '{field}' with canonical type '{canonicalType}'.");
            }
        }
    }
}
