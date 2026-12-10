using System;
using ECSave.EcsGateway.Managed;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;

namespace ECSave.Registration
{
    public interface ISharedSnapshotValueResolver
    {
        void Resolve(in SharedSnapshotValueArgs args);
    }

    public readonly struct SharedSnapshotValueArgs
    {
        internal readonly EntityManager Manager;
        internal readonly NativeArray<int> SharedIndices;
        internal readonly NativeArray<byte> Values;
        internal readonly int ValueByteOffset;
        internal readonly int ValueStride;

        internal SharedSnapshotValueArgs(EntityManager manager, NativeArray<int> sharedIndices,
            NativeArray<byte> values, int valueByteOffset, int valueStride)
        {
            Manager = manager;
            SharedIndices = sharedIndices;
            Values = values;
            ValueByteOffset = valueByteOffset;
            ValueStride = valueStride;
        }
    }

    public static class GeneratedSharedSnapshotValueResolver
    {
        public static unsafe void Resolve<T>(in SharedSnapshotValueArgs args) where T : unmanaged, ISharedComponentData
        {
            if (!args.SharedIndices.IsCreated || !args.Values.IsCreated || args.ValueByteOffset < 0 ||
                args.ValueStride != sizeof(T) || args.ValueByteOffset + (long)args.SharedIndices.Length * sizeof(T) > args.Values.Length)
                throw new ArgumentException("The shared snapshot destination does not match the requested type and indices.", nameof(args));

            foreach (int index in args.SharedIndices)
                if (index == -1) throw new ArgumentException("A captured shared value has no index.", nameof(args));

            byte* output = (byte*)args.Values.GetUnsafePtr() + args.ValueByteOffset;
            for (int row = 0; row < args.SharedIndices.Length; row++)
            {
                var value = EcsStructural.GetSharedSnapshotValue<T>(args.Manager, args.SharedIndices[row]);
                UnsafeUtility.MemCpy(output + row * sizeof(T), &value, sizeof(T));
            }
        }
    }
}
