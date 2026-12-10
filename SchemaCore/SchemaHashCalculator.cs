using System;
using System.Collections.Generic;
using System.Text;

namespace ECSave.Schema
{
    /// <summary>
    /// SchemaHash（14.4 節、ADR-021・033）：ASCII "ECSSH1" に続けて、リーフのフィールドを宣言順に
    /// UTF-8(パス) 0x00 UTF-8(正準な型名) 0x00 で連結し、SHA-256 の先頭 16 バイトを返す。
    /// v1 出荷時点で凍結する。
    /// </summary>
    internal static class SchemaHashCalculator
    {
        public const int HashSize = 16;
        private static readonly byte[] Prefix = Encoding.ASCII.GetBytes("ECSSH1");

        public static byte[] BuildInput(IReadOnlyList<FieldModel> fields)
        {
            if (fields == null) throw new ArgumentNullException(nameof(fields));
            var utf8 = new UTF8Encoding(false, true);
            int total = Prefix.Length;
            var paths = new byte[fields.Count][];
            var types = new byte[fields.Count][];
            for (int i = 0; i < fields.Count; i++)
            {
                if (fields[i].Path.IndexOf('\0') >= 0 || fields[i].CanonicalType.IndexOf('\0') >= 0)
                    throw new ArgumentException("field contains NUL");
                paths[i] = utf8.GetBytes(fields[i].Path);
                types[i] = utf8.GetBytes(fields[i].CanonicalType);
                total += paths[i].Length + 1 + types[i].Length + 1;
            }
            var buf = new byte[total];
            int o = 0;
            Buffer.BlockCopy(Prefix, 0, buf, o, Prefix.Length); o += Prefix.Length;
            for (int i = 0; i < fields.Count; i++)
            {
                Buffer.BlockCopy(paths[i], 0, buf, o, paths[i].Length); o += paths[i].Length; buf[o++] = 0;
                Buffer.BlockCopy(types[i], 0, buf, o, types[i].Length); o += types[i].Length; buf[o++] = 0;
            }
            return buf;
        }

        public static byte[] Compute(IReadOnlyList<FieldModel> fields) => ComputePrefix(BuildInput(fields));

        public static byte[] ComputeFullNameHash(string fullName) => ComputePrefix(Encoding.UTF8.GetBytes(fullName));

        private static byte[] ComputePrefix(byte[] input)
        {
            byte[] full = Sha256.Hash(input);
            var head = new byte[HashSize];
            Buffer.BlockCopy(full, 0, head, 0, HashSize);
            return head;
        }
    }
}
