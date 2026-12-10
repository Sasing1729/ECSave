using System.Diagnostics;
using Unity.Entities;
using UnityEngine;

namespace ECSave.Baking
{
    public static class BaseSourceBakerExtensions
    {
        [Conditional("UNITY_EDITOR")]
        public static void SetAdditionalEntityKey(this IBaker baker, Entity entity, Component authoring, string stableKey)
        {
#if UNITY_EDITOR
            if (baker == null) throw new System.ArgumentNullException(nameof(baker));
            if (authoring == null) throw new System.ArgumentNullException(nameof(authoring));
            ulong key = BaseSourceBakingIdentity.ForAdditionalEntity(UnityEditor.GlobalObjectId.GetGlobalObjectIdSlow(authoring), stableKey);
            baker.AddComponent(entity, new ECSave.EcsGateway.Unmanaged.ECSaveSourceKey { Value = key });
#endif
        }
    }
}
