using ECSave.EcsGateway.Managed;
using UnityEngine;

namespace ECSave
{
    [DisallowMultipleComponent]
    [AddComponentMenu("ECSave/Placed SubScene Instance")]
    public sealed class PlacedSubSceneInstance : MonoBehaviour
    {
        [SerializeField, Tooltip("The GameObject with the original SubScene component.")]
        private GameObject source;
        [SerializeField, HideInInspector] private ulong instanceKey;
        [SerializeField, HideInInspector] private string keyOwner;

        internal Unity.Entities.Hash128 GetSceneGuid() => EcsBaseSource.GetAuthoredSceneGuid(source);
        internal void ValidateSource() => GetSceneGuid();
        internal ulong InstanceKey => instanceKey;
        internal string KeyOwner => keyOwner;

        internal void SetEditorIdentity(ulong key, string owner)
        {
            instanceKey = key;
            keyOwner = owner;
        }
    }
}
