using System;

namespace ECSave.Registration.GeneratedCodec
{
    public readonly struct LayoutHash
    {
        internal Bytes16 Value { get; }
        public LayoutHash(ulong low, ulong high) => Value = new Bytes16(low, high);
    }

    public enum GeneratedTypeKind : byte
    {
        Component = (byte)global::ECSave.TypeKind.Component,
        Buffer = (byte)global::ECSave.TypeKind.Buffer,
        SharedComponent = (byte)global::ECSave.TypeKind.SharedComponent,
        ChunkComponent = (byte)global::ECSave.TypeKind.ChunkComponent,
    }

    [Flags]
    public enum GeneratedTypeFlags : ushort
    {
        Enableable = (ushort)global::ECSave.TypeFlags.Enableable,
        ZeroSize = (ushort)global::ECSave.TypeFlags.ZeroSize,
        HasEntityRef = (ushort)global::ECSave.TypeFlags.HasEntityRef,
        TrackExcluded = (ushort)global::ECSave.TypeFlags.TrackExcluded,
        CollectOnDestroy = (ushort)global::ECSave.TypeFlags.CollectOnDestroy,
        HasFilter = (ushort)global::ECSave.TypeFlags.HasFilter,
        BlockCopy = (ushort)global::ECSave.TypeFlags.BlockCopy,
    }

    public enum GeneratedFieldCode : byte
    {
        Bool = (byte)global::ECSave.FieldCode.Bool,
        U8 = (byte)global::ECSave.FieldCode.U8,
        I8 = (byte)global::ECSave.FieldCode.I8,
        U16 = (byte)global::ECSave.FieldCode.U16,
        I16 = (byte)global::ECSave.FieldCode.I16,
        U32 = (byte)global::ECSave.FieldCode.U32,
        I32 = (byte)global::ECSave.FieldCode.I32,
        U64 = (byte)global::ECSave.FieldCode.U64,
        I64 = (byte)global::ECSave.FieldCode.I64,
        F32 = (byte)global::ECSave.FieldCode.F32,
        F64 = (byte)global::ECSave.FieldCode.F64,
        Char = (byte)global::ECSave.FieldCode.Char,
        EntityRef = (byte)global::ECSave.FieldCode.EntityRef,
        FixedString = (byte)global::ECSave.FieldCode.FixedString,
        FixedList = (byte)global::ECSave.FieldCode.FixedList,
        FixedBuffer = (byte)global::ECSave.FieldCode.FixedBuffer,
    }
}
