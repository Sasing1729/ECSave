namespace ECSave.Codec
{
    /// <summary>Generated unmanaged codec for one registered ECS type.</summary>
    public unsafe interface ISectionKernel
    {
        void Encode(in KernelEncodeArgs args, ref ErrorWriter errors);
        void Decode(in KernelDecodeArgs args, ref ErrorWriter errors);
    }
}
