namespace ECSave.Codec.Format
{
    public unsafe interface IHash64
    {
        ulong Hash(byte* data, long length);
    }
}
