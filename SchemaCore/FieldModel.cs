using System;

namespace ECSave.Schema
{
    /// <summary>Roslyn にも Reflection にも依存しない、リーフのフィールドの中立モデル（14.4 節）。ネストした構造体は展開済みで渡す。</summary>
    internal readonly struct FieldModel : IEquatable<FieldModel>
    {
        public string Path { get; }            // 例：Stats.Hp
        public string CanonicalType { get; }   // CanonicalName が作る正準な型名

        public FieldModel(string path, string canonicalType)
        {
            Path = path ?? throw new ArgumentNullException(nameof(path));
            CanonicalType = canonicalType ?? throw new ArgumentNullException(nameof(canonicalType));
        }

        public bool Equals(FieldModel other) => Path == other.Path && CanonicalType == other.CanonicalType;
        public override bool Equals(object obj) => obj is FieldModel f && Equals(f);
        public override int GetHashCode() => unchecked((Path.GetHashCode() * 397) ^ CanonicalType.GetHashCode());
    }
}
