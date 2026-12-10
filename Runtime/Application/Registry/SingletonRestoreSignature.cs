using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using ECSave.Codec.Format;
using ECSave.Codec.Store;
using ECSave.Dod.Store;
using ECSave.EcsGateway.Managed;

namespace ECSave.Application.Registry
{
    internal static class SingletonRestoreSignature
    {
        internal static Bytes16 ForCondition(in EntityMatch match)
        {
            using var bytes = new MemoryStream();
            using var writer = new BinaryWriter(bytes, Encoding.UTF8);
            writer.Write((byte)1);
            WriteClause(writer, match.AllTypes);
            WriteClause(writer, match.AnyTypes);
            WriteClause(writer, match.NoneTypes);
            return Digest(bytes);
        }

        internal static bool TryForGroup(IReadOnlyList<ulong> savedTypeKeys, in CompiledRegistryView registry,
            out Bytes16 signature)
        {
            signature = default;
            if (savedTypeKeys.Count == 0) return false;
            using var bytes = new MemoryStream();
            using var writer = new BinaryWriter(bytes, Encoding.UTF8);
            writer.Write((byte)2);
            writer.Write(savedTypeKeys.Count);
            ulong previousKey = 0;
            foreach (ulong key in savedTypeKeys)
            {
                if (key <= previousKey || !registry.TryFindByTypeKey(key, out int index)) return false;
                TypeDescriptor type = registry.Types[index];
                if (!type.RestoreToExistingSingleton) return false;
                writer.Write(key);
                writer.Write(type.SingletonConditionSignature.Low);
                writer.Write(type.SingletonConditionSignature.High);
                previousKey = key;
            }
            signature = Digest(bytes);
            return true;
        }

        private static void WriteClause(BinaryWriter writer, Type[] types)
        {
            var identities = new SortedSet<string>(StringComparer.Ordinal);
            foreach (Type type in types)
            {
                using var bytes = new MemoryStream();
                using var identity = new BinaryWriter(bytes, Encoding.UTF8);
                WriteTypeIdentity(identity, type);
                identity.Write(EcsTypes.IsEnableableComponent(type));
                identities.Add(Convert.ToBase64String(bytes.ToArray()));
            }
            writer.Write(identities.Count);
            foreach (string identity in identities) writer.Write(identity);
        }

        private static void WriteTypeIdentity(BinaryWriter writer, Type type)
        {
            Type definition = type.IsConstructedGenericType ? type.GetGenericTypeDefinition() : type;
            writer.Write(definition.Assembly.GetName().Name);
            writer.Write(definition.FullName);
            Type[] arguments = type.IsConstructedGenericType ? type.GetGenericArguments() : Type.EmptyTypes;
            writer.Write(arguments.Length);
            foreach (Type argument in arguments) WriteTypeIdentity(writer, argument);
        }

        private static unsafe Bytes16 Digest(MemoryStream bytes)
        {
            using var sha = SHA256.Create();
            bytes.Position = 0;
            byte[] hash = sha.ComputeHash(bytes);
            fixed (byte* data = hash)
                return new Bytes16(CanonicalFormat.ReadU64(data), CanonicalFormat.ReadU64(data + 8));
        }
    }
}
