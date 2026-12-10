using ECSave.Codec.Format;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;

namespace ECSave.Dod.Jobs
{
    [BurstCompile]
    internal unsafe struct CompressSaveDataJob : IJob
    {
        [ReadOnly] internal NativeArray<byte> Input;
        [WriteOnly] internal NativeArray<byte> Output;
        [WriteOnly] internal NativeArray<int> Written;
        [WriteOnly] internal NativeArray<CompressionError> Error;

        public void Execute()
        {
            Error[0] = Compression.Compress((byte*)Input.GetUnsafeReadOnlyPtr(), Input.Length,
                (byte*)Output.GetUnsafePtr(), Output.Length, out long written);
            Written[0] = (int)written;
        }
    }
}
