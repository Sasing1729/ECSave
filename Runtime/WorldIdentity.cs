using System;
using System.Text;

namespace ECSave
{
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
    public readonly struct WorldIdentity : IEquatable<WorldIdentity>
    {
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
        private readonly string _value;

        public WorldIdentity(string value)
        {
            _value = string.IsNullOrEmpty(value) ? null : value;
            try
            {
                if (_value != null && Utf8.GetByteCount(_value) > SaveFormatConstants.MaxWorldIdentityBytes)
                    throw new ArgumentException("World identity exceeds 1024 UTF-8 bytes.", nameof(value));
            }
            catch (EncoderFallbackException error)
            {
                throw new ArgumentException("World identity contains invalid Unicode.", nameof(value), error);
            }
        }

        public string Value => _value ?? string.Empty;

        internal byte[] ToUtf8() => _value == null ? Array.Empty<byte>() : Utf8.GetBytes(_value);

        public bool Equals(WorldIdentity other) => StringComparer.Ordinal.Equals(_value, other._value);
        public override bool Equals(object obj) => obj is WorldIdentity identity && Equals(identity);
        public override int GetHashCode() => _value == null ? 0 : StringComparer.Ordinal.GetHashCode(_value);
    }
}
