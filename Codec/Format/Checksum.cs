namespace ECSave.Codec.Format
{
    public static unsafe class Checksum
    {
        public const int BlockSize = 1 << 20;
        public const int MaxBlocks = 512;
        public const int FieldSize = 4;

        public static int BlockCount(long length)
        {
            return length <= 0 ? 0 : (int)((length + BlockSize - 1) / BlockSize);
        }

        public static bool NeedsScratch(long length, long checksumOffset, int blockIndex)
        {
            long start = (long)blockIndex * BlockSize;
            long end = start + BlockSize;
            if (end > length) end = length;
            return checksumOffset < end && checksumOffset + FieldSize > start;
        }

        public static ulong HashBlock<T>(T hasher, byte* data, long length, long checksumOffset, int blockIndex, byte* scratch)
            where T : struct, IHash64
        {
            long start = (long)blockIndex * BlockSize;
            long end = start + BlockSize;
            if (end > length) end = length;
            int size = (int)(end - start);
            if (!NeedsScratch(length, checksumOffset, blockIndex)) return hasher.Hash(data + start, size);

            CanonicalFormat.CopyBlock(scratch, data + start, size);
            for (int i = 0; i < FieldSize; i++)
            {
                long p = checksumOffset + i - start;
                if (p >= 0 && p < size) scratch[p] = 0;
            }
            return hasher.Hash(scratch, size);
        }

        public static uint Combine<T>(T hasher, ulong* blockHashes, int count, byte* tmp) where T : struct, IHash64
        {
            for (int i = 0; i < count; i++) CanonicalFormat.WriteU64(tmp + 8 * i, blockHashes[i]);
            return (uint)hasher.Hash(tmp, 8L * count);
        }

        public static bool TryCompute<T>(T hasher, byte* data, long length, long checksumOffset, byte* scratch, out uint checksum)
            where T : struct, IHash64
        {
            checksum = 0;
            if (length < 0 || checksumOffset < 0 || checksumOffset + FieldSize > length) return false;
            int blocks = BlockCount(length);
            if (blocks > MaxBlocks) return false;

            ulong* hashes = stackalloc ulong[MaxBlocks];
            byte* tmp = stackalloc byte[MaxBlocks * 8];
            for (int b = 0; b < blocks; b++)
            {
                if (scratch == null && NeedsScratch(length, checksumOffset, b)) return false;
                hashes[b] = HashBlock(hasher, data, length, checksumOffset, b, scratch);
            }
            checksum = Combine(hasher, hashes, blocks, tmp);
            return true;
        }
    }
}
