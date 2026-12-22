#if UNITY_EDITOR
using System;
using System.Buffers.Binary;
using System.Text;
using ECSave.Schema;
using UnityEditor;

namespace ECSave.Baking
{
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
    internal static class BaseSourceBakingIdentity
    {
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);

        internal static ulong ForPrimaryEntity(GlobalObjectId authoringObject) =>
            Compute("ECSaveSourceKey/1/Primary", authoringObject, "");

        internal static bool IsPersistent(GlobalObjectId authoringId) =>
            authoringId.targetObjectId != 0 && authoringId.assetGUID != default;

        internal static ulong ForAdditionalEntity(GlobalObjectId authoringComponent, string stableKey)
        {
            if (string.IsNullOrWhiteSpace(stableKey))
                throw new ArgumentException("An additional Entity requires a stable key.", nameof(stableKey));
            return Compute("ECSaveSourceKey/1/Additional", authoringComponent, stableKey);
        }

        private static ulong Compute(string domain, GlobalObjectId authoringId, string stableKey)
        {
            if (!IsPersistent(authoringId))
                throw new ArgumentException("Save the authoring object before deriving an Entity key.", nameof(authoringId));

            byte[] hash = Sha256.Hash(Utf8.GetBytes(domain + "\n" + authoringId + "\n" + stableKey));
            return BinaryPrimitives.ReadUInt64LittleEndian(hash);
        }
    }
}
#endif
