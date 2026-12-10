using System;
using System.Globalization;

namespace ECSave.Schema
{
    /// <summary>正準な型名（14.4 節）。ネストした構造体は型名ではなく展開したフィールドで表すため、ここには現れない。</summary>
    internal static class CanonicalName
    {
        public const string Bool = "bool", U8 = "u8", I8 = "i8", U16 = "u16", I16 = "i16",
            U32 = "u32", I32 = "i32", U64 = "u64", I64 = "i64", F32 = "f32", F64 = "f64",
            Char = "char", Entity = "Entity";

        public static string Enum(string baseCanonicalName) => "enum:" + Require(baseCanonicalName);
        public static string FixedString(int bytes) => "FixedString:" + Positive(bytes);
        public static string FixedList(int bytes, string elementCanonicalName)
            => "FixedList:" + Positive(bytes) + ":" + Require(elementCanonicalName);
        public static string Fixed(string elementCanonicalName, int count)
            => "fixed:" + Require(elementCanonicalName) + ":" + Positive(count);

        private static string Require(string s)
        {
            if (string.IsNullOrEmpty(s)) throw new ArgumentException("name is empty");
            return s;
        }

        private static string Positive(int n)
        {
            if (n <= 0) throw new ArgumentOutOfRangeException(nameof(n));
            return n.ToString(CultureInfo.InvariantCulture);
        }
    }

    internal static class CanonicalLayoutSize
    {
        internal static bool TryGetCanonicalSize(string canonical, out int size)
        {
            size = 0;
            if (string.IsNullOrEmpty(canonical)) return false;
            if (canonical.StartsWith("enum:", StringComparison.Ordinal))
                return TryGetCanonicalSize(canonical.Substring("enum:".Length), out size);
            switch (canonical)
            {
                case "bool": case "u8": case "i8": size = 1; return true;
                case "u16": case "i16": case "char": size = 2; return true;
                case "u32": case "i32": case "f32": case "Entity": size = 4; return true;
                case "u64": case "i64": case "f64": size = 8; return true;
            }
            if (canonical.StartsWith("FixedString:", StringComparison.Ordinal))
            {
                if (!TryParsePositive(canonical.Substring("FixedString:".Length), out int bytes) || bytes < 3) return false;
                size = bytes - 1;
                return true;
            }
            if (canonical.StartsWith("FixedList:", StringComparison.Ordinal))
            {
                int separator = canonical.IndexOf(':', "FixedList:".Length);
                if (separator < 0 || !TryParsePositive(canonical.Substring("FixedList:".Length, separator - "FixedList:".Length), out int bytes) ||
                    !TryGetRuntimeSize(canonical.Substring(separator + 1), out int runtimeElementSize) ||
                    !TryGetCanonicalSize(canonical.Substring(separator + 1), out int canonicalElementSize) || runtimeElementSize <= 0)
                    return false;
                int capacity = Math.Max(0, (bytes - 2) / runtimeElementSize);
                long total = 2L + (long)capacity * canonicalElementSize;
                if (total > int.MaxValue) return false;
                size = (int)total;
                return true;
            }
            if (canonical.StartsWith("fixed:", StringComparison.Ordinal))
            {
                int separator = canonical.LastIndexOf(':');
                if (separator < "fixed:".Length || !TryParsePositive(canonical.Substring(separator + 1), out int count) ||
                    !TryGetCanonicalSize(canonical.Substring("fixed:".Length, separator - "fixed:".Length), out int elementSize))
                    return false;
                long total = (long)count * elementSize;
                if (total > int.MaxValue) return false;
                size = (int)total;
                return true;
            }
            return false;
        }

        private static bool TryGetRuntimeSize(string canonical, out int size)
        {
            size = 0;
            if (canonical.StartsWith("enum:", StringComparison.Ordinal)) return TryGetRuntimeSize(canonical.Substring(5), out size);
            switch (canonical)
            {
                case "bool": case "u8": case "i8": size = 1; return true;
                case "u16": case "i16": case "char": size = 2; return true;
                case "u32": case "i32": case "f32": size = 4; return true;
                case "u64": case "i64": case "f64": size = 8; return true;
                case "Entity": size = 8; return true;
            }
            if (canonical.StartsWith("FixedString:", StringComparison.Ordinal) || canonical.StartsWith("FixedList:", StringComparison.Ordinal))
            {
                int start = canonical.IndexOf(':') + 1;
                int end = canonical.IndexOf(':', start);
                string number = end < 0 ? canonical.Substring(start) : canonical.Substring(start, end - start);
                return TryParsePositive(number, out size);
            }
            if (canonical.StartsWith("fixed:", StringComparison.Ordinal))
            {
                int separator = canonical.LastIndexOf(':');
                if (separator < "fixed:".Length || !TryParsePositive(canonical.Substring(separator + 1), out int count) ||
                    !TryGetRuntimeSize(canonical.Substring("fixed:".Length, separator - "fixed:".Length), out int elementSize)) return false;
                long total = (long)count * elementSize;
                if (total > int.MaxValue) return false;
                size = (int)total;
                return true;
            }
            return false;
        }

        private static bool TryParsePositive(string text, out int value) =>
            int.TryParse(text, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out value) && value > 0;
    }
}
