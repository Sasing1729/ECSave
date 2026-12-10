using System.ComponentModel;
using ECSave.Application.Registry;

namespace ECSave.Registration
{
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static class GeneratedIdentityRegistration
    {
        public static void Register<T>(GeneratedCodec.LayoutHash hash) where T : unmanaged => Register<T>(hash.Value);

        internal static void Register<T>(Bytes16 fullNameHash) where T : unmanaged
        {
            if (LockSchemaLayouts.Generated.TryGetIdentity(fullNameHash, out ulong typeKey))
                IdentityTypeTable.Register<T>(typeKey);
        }
    }
}
