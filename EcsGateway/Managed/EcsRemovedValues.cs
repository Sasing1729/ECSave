using System;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;

namespace ECSave.EcsGateway.Managed
{
    /// <summary>Copies one Component or Buffer between the World and caller-owned rollback storage.</summary>
    internal static class EcsRemovedValues
    {
        internal static int Measure(EntityManager manager, Entity entity, ComponentType type, int stride)
        {
            if (type.IsBuffer)
            {
                var chunk = manager.GetChunk(entity);
                int row = FindRow(manager, chunk, entity);
                var handle = manager.GetDynamicComponentTypeHandle(ComponentType.ReadOnly(type.TypeIndex));
                var buffer = chunk.GetUntypedBufferAccessor(ref handle);
                RequireBufferStride(stride, buffer.ElementSize);
                return checked(buffer.GetBufferLength(row) * stride);
            }
            return stride;
        }

        internal static bool Capture(EntityManager manager, Entity entity, ComponentType type, int stride,
            NativeArray<byte> destination) => Transfer(manager, entity, type, stride, destination, restore: false);

        internal static void Restore(EntityManager manager, Entity entity, ComponentType type, int stride,
            NativeArray<byte> source, bool enabled) => Transfer(manager, entity, type, stride, source, restore: true, enabled);

        private static unsafe bool Transfer(EntityManager manager, Entity entity, ComponentType type, int stride,
            NativeArray<byte> bytes, bool restore, bool enabled = true)
        {
            var chunk = manager.GetChunk(entity);
            int row = FindRow(manager, chunk, entity);
            var mode = restore ? ComponentType.ReadWrite(type.TypeIndex) : ComponentType.ReadOnly(type.TypeIndex);
            var handle = manager.GetDynamicComponentTypeHandle(mode);
            void* world = null;
            if (type.IsBuffer)
            {
                var buffer = chunk.GetUntypedBufferAccessor(ref handle);
                RequireBufferStride(stride, buffer.ElementSize);
                if (restore) buffer.ResizeUninitialized(row, bytes.Length / stride);
                world = restore ? buffer.GetUnsafePtrAndLength(row, out _) : buffer.GetUnsafeReadOnlyPtrAndLength(row, out _);
                if (checked(buffer.GetBufferLength(row) * stride) != bytes.Length)
                    throw new InvalidOperationException("A removed buffer changed while capturing its value.");
            }
            else if (stride != 0)
            {
                var data = chunk.GetDynamicComponentDataArrayReinterpret<byte>(ref handle, stride);
                world = (byte*)(restore ? NativeArrayUnsafeUtility.GetUnsafePtr(data) : NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(data))
                    + row * stride;
            }

            if (restore)
            {
                if (bytes.Length != 0) UnsafeUtility.MemCpy(world, NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(bytes), bytes.Length);
                if (type.TypeIndex.IsEnableable) chunk.SetComponentEnabled(ref handle, row, enabled);
                return enabled;
            }
            if (bytes.Length != 0) UnsafeUtility.MemCpy(NativeArrayUnsafeUtility.GetUnsafePtr(bytes), world, bytes.Length);
            return !type.TypeIndex.IsEnableable || chunk.IsComponentEnabled(ref handle, row);
        }

        private static int FindRow(EntityManager manager, ArchetypeChunk chunk, Entity entity)
        {
            var members = EcsStructural.GetApplyChunkMembers(manager, chunk);
            for (int i = 0; i < members.Length; i++)
                if (members[i] == entity) return i;
            throw new InvalidOperationException("The removal target is not in its current chunk.");
        }

        private static void RequireBufferStride(int stride, int elementSize)
        {
            if (stride <= 0 || stride != elementSize)
                throw new ArgumentException("The removal backup stride does not match the runtime buffer element size.", nameof(stride));
        }
    }
}
