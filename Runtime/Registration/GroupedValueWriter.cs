using System;
using ECSave.EcsGateway.Managed;
using ECSave.EcsGateway.Unmanaged;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;

namespace ECSave.Registration
{
    /// <summary>Executes one prepared main-thread write of a Shared or Chunk Component value.</summary>
    public interface IGroupedValueWriter
    {
        void Write(in GroupedValueWriteArgs args);
    }

    /// <summary>Prepared A6 write. Application supplies the target and owns the staging buffers.</summary>
    public readonly struct GroupedValueWriteArgs
    {
        internal readonly TypeKind Kind;
        internal readonly EntityManager Manager;
        internal readonly ApplySection Section;
        internal readonly NativeArray<Entity> Entities;
        internal readonly ArchetypeChunk Chunk;
        internal readonly NativeArray<byte> Values;
        internal readonly int ValueIndex;
        internal readonly int ValueStride;

        internal GroupedValueWriteArgs(EntityManager manager, in ApplySection section,
            NativeArray<Entity> entities, NativeArray<byte> values, int valueIndex, int valueStride)
        {
            Kind = TypeKind.SharedComponent;
            Manager = manager;
            Section = section;
            Entities = entities;
            Chunk = default;
            Values = values;
            ValueIndex = valueIndex;
            ValueStride = valueStride;
        }

        internal GroupedValueWriteArgs(EntityManager manager, in ApplySection section,
            ArchetypeChunk chunk, NativeArray<byte> values, int valueIndex, int valueStride)
        {
            Kind = TypeKind.ChunkComponent;
            Manager = manager;
            Section = section;
            Entities = default;
            Chunk = chunk;
            Values = values;
            ValueIndex = valueIndex;
            ValueStride = valueStride;
        }
    }

    /// <summary>Uses the generated type argument to pass one staging value to the ECS gateway.</summary>
    public static class GeneratedGroupedValueWriter
    {
        public static void WriteShared<T>(in GroupedValueWriteArgs args)
            where T : unmanaged, ISharedComponentData
        {
            RequireWrite(in args, TypeKind.SharedComponent);
            if (!args.Entities.IsCreated)
                throw new ArgumentException("A SharedComponent write requires a target array.", nameof(args));

            var value = ReadValue<T>(in args);
            EcsStructural.SetSharedValue(args.Manager, in args.Section, args.Entities, in value);
        }

        public static void WriteChunk<T>(in GroupedValueWriteArgs args)
            where T : unmanaged, IComponentData
        {
            RequireWrite(in args, TypeKind.ChunkComponent);
            EcsStructural.RequireLoadChunkType<T>(args.Chunk);
            if (args.ValueStride == 0 && EcsStructural.IsZeroSizeChunkValue<T>()) return;

            var value = ReadValue<T>(in args);
            EcsStructural.SetChunkValue(args.Manager, in args.Section, args.Chunk, in value);
        }

        private static void RequireWrite(in GroupedValueWriteArgs args, TypeKind kind)
        {
            if (!args.Section.IsValid)
                throw new InvalidOperationException("An apply section is required.");
            if (args.Kind != kind)
                throw new ArgumentException("The grouped write target has the wrong kind.", nameof(args));
        }

        private static unsafe T ReadValue<T>(in GroupedValueWriteArgs args) where T : unmanaged
        {
            if (args.ValueStride != sizeof(T))
                throw new ArgumentException("The staging stride does not match the runtime value size.", nameof(args));

            long offset = (long)args.ValueIndex * args.ValueStride;
            if (!args.Values.IsCreated || offset < 0 || offset + sizeof(T) > args.Values.Length)
                throw new ArgumentException("The requested grouped value is outside the staging buffer.", nameof(args));

            T value = default;
            byte* bytes = (byte*)NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(args.Values);
            UnsafeUtility.MemCpy(&value, bytes + offset, sizeof(T));
            return value;
        }
    }
}
