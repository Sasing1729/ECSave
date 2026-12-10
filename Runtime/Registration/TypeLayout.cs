using ECSave;
using Unity.Jobs;

namespace ECSave.Registration
{
    /// <summary>Generated runtime layout metadata for one persisted type.</summary>
    public sealed class TypeLayout
    {
        public GeneratedCodec.LayoutHash GeneratedFullNameHash { set => FullNameHash = value.Value; }
        public GeneratedCodec.LayoutHash GeneratedSchemaHash { set => SchemaHash = value.Value; }
        public GeneratedCodec.GeneratedTypeKind GeneratedKind { set => Kind = (TypeKind)value; }
        public GeneratedCodec.GeneratedTypeFlags GeneratedFlags { set => Flags = (TypeFlags)value; }
        internal Bytes16 FullNameHash;
        internal Bytes16 SchemaHash;
        internal TypeKind Kind;
        internal TypeFlags Flags;
        public int ElementSize;
        public int RuntimeSize;
        public FieldLayout[] Fields;
    }

    /// <summary>Generated leaf-field layout used by the section codec.</summary>
    public struct FieldLayout
    {
        public string Path;
        public int RuntimeOffset, CanonicalOffset;
        public ushort Size;
        public GeneratedCodec.GeneratedFieldCode GeneratedCode { set => Code = (FieldCode)value; }
        internal FieldCode Code;
        public byte Flags;
    }

    /// <summary>Managed adapter implemented by generated per-type schedulers.</summary>
    public interface IKernelScheduler
    {
        TypeLayout Layout { get; }
        JobHandle ScheduleEncode(in SectionArgs args, JobHandle dependency);
        JobHandle ScheduleDecode(in SectionArgs args, JobHandle dependency);
    }
}
