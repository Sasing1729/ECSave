using System;
using ECSave.EcsGateway.Managed;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;

namespace ECSave.Registration
{
    /// <summary>Copies one Chunk Component value into a buffer supplied by Application.</summary>
    public interface IChunkValueReader
    {
        void Read(in ChunkValueReadArgs args);
    }

    public readonly struct ChunkValueReadArgs
    {
        internal readonly EntityManager Manager;
        internal readonly ArchetypeChunk Chunk;
        internal readonly NativeArray<byte> Values;
        internal readonly int ValueIndex;
        internal readonly int ValueStride;

        internal ChunkValueReadArgs(EntityManager manager, ArchetypeChunk chunk, NativeArray<byte> values,
            int valueIndex, int valueStride)
        {
            Manager = manager;
            Chunk = chunk;
            Values = values;
            ValueIndex = valueIndex;
            ValueStride = valueStride;
        }
    }

    /// <summary>Uses the generated type argument to read one value through the ECS gateway.</summary>
    public static class GeneratedChunkValueReader
    {
        public static unsafe void Read<T>(in ChunkValueReadArgs args) where T : unmanaged, IComponentData
        {
            int size = EcsStructural.IsZeroSizeChunkValue<T>() ? 0 : sizeof(T);
            if (args.ValueStride != size || args.ValueIndex < 0)
                throw new ArgumentException("Invalid destination for a Chunk Component value.", nameof(args));
            if (size == 0) return;

            long offset = (long)args.ValueIndex * size;
            if (!args.Values.IsCreated || offset + size > args.Values.Length)
                throw new ArgumentException("The Chunk Component value falls outside the destination buffer.", nameof(args));

            var value = EcsStructural.GetChunkValue<T>(args.Manager, args.Chunk);
            byte* bytes = (byte*)NativeArrayUnsafeUtility.GetUnsafePtr(args.Values);
            UnsafeUtility.MemCpy(bytes + offset, &value, size);
        }
    }
}
