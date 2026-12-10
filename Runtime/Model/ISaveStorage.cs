using System.IO;

namespace ECSave
{
    public interface ISaveStorage
    {
        Stream OpenWrite();
        void CommitWrite(Stream stream);
        void AbortWrite(Stream stream);
        Stream OpenRead();
    }
}
