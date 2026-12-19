using System;

namespace ECSave
{
    public enum TypeKind : byte { Component = 1, Buffer = 2, SharedComponent = 3, ChunkComponent = 4 }

    [Flags]
    public enum TypeFlags : ushort
    {
        Enableable = 1, ZeroSize = 2, HasEntityRef = 4, TrackExcluded = 8,
        CollectOnDestroy = 16, HasFilter = 32, BlockCopy = 64,
    }

    /// <summary>正準形式の型コード。EntityRef は 4 バイトの参照識別子（13）。</summary>
    public enum FieldCode : byte
    {
        Bool = 1, U8, I8, U16, I16, U32, I32, U64, I64, F32, F64, Char, EntityRef, FixedString, FixedList, FixedBuffer,
    }

    /// <summary>E-32 2.2.3。カーネルの引数が使うため Contracts に置く（D-2）。</summary>
    public enum FixedValueRepairPolicy { Repair = 0, Fail = 1 }

    internal enum SectionKind : ushort
    {
        EntityTable = 1, Component, Buffer, SharedComponent, ChunkComponent, BaseSource, FilterMatch, SingletonBindings, RestoreRequirements,
    }
}
