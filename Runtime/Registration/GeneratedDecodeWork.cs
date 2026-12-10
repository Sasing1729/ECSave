using Unity.Burst.Intrinsics;
using Unity.Entities;

namespace ECSave.Registration.GeneratedCodec
{
    public struct BufferDecodeWork<TKernel> where TKernel : struct, ISectionKernel
    {
        private GeneratedBufferDecodeWork<KernelAdapter<TKernel>> _work;

        internal BufferDecodeWork(GeneratedBufferDecodeWork<KernelAdapter<TKernel>> work) => _work = work;

        public void Execute(in ArchetypeChunk chunk, int chunkIndex, bool useEnabledMask, in v128 enabledMask) =>
            _work.Execute(in chunk, chunkIndex, useEnabledMask, in enabledMask);
    }

    public struct ComponentDecodeWork<TKernel, TComponent>
        where TKernel : struct, ISectionKernel
        where TComponent : unmanaged, IComponentData
    {
        private GeneratedComponentDecodeWork<KernelAdapter<TKernel>, TComponent> _work;

        internal ComponentDecodeWork(GeneratedComponentDecodeWork<KernelAdapter<TKernel>, TComponent> work) => _work = work;

        public void Execute(in ArchetypeChunk chunk, int chunkIndex, bool useEnabledMask, in v128 enabledMask) =>
            _work.Execute(in chunk, chunkIndex, useEnabledMask, in enabledMask);
    }
}
