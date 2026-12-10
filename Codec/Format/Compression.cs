namespace ECSave.Codec.Format
{
    public enum CompressionError : byte
    {
        None = 0,
        BadMagic,
        UnsupportedAlgorithm,
        SizeOutOfRange,
        BlockCountMismatch,
        BadBlockMode,
        BadStoredSize,
        RatioExceeded,
        DecodeFailed,
        TrailingBytes,
        TruncatedInput,
        OutputTooSmall,
    }

    public struct CompressedHeader
    {
        public byte Algorithm;
        public uint UncompressedSize;
        public uint BlockCount;
    }

    public static unsafe class Compression
    {
        public const int HeaderSize = 13;
        public const int BlockHeaderSize = 5;
        public const byte AlgorithmLz4 = 1;
        public const byte ModeStored = 0;
        public const byte ModeLz4 = 1;
        public const int BlockSize = 1 << 20;
        public const long MaxUncompressedSize = 512L * 1024 * 1024;
        public const long MinUncompressedSize = 16;
        public const int MaxRatio = 255;

        public static long BlockCountFor(long uncompressedSize)
        {
            return (uncompressedSize + BlockSize - 1) / BlockSize;
        }

        public static int BlockLength(long uncompressedSize, long blockIndex)
        {
            long start = blockIndex * BlockSize;
            long rest = uncompressedSize - start;
            return (int)(rest < BlockSize ? rest : BlockSize);
        }

        public static long MaxCompressedSize(long srcLen)
        {
            return HeaderSize + BlockCountFor(srcLen) * BlockHeaderSize + srcLen;
        }

        public static bool IsEffective(long compressedTotal, long srcLen)
        {
            return compressedTotal < srcLen;
        }

        public static void CompressBlock(byte* src, int len, byte* dst, out byte mode, out int stored)
        {
            int n = Lz4.Compress(src, len, dst, len - 1);
            if (n >= 0)
            {
                mode = ModeLz4;
                stored = n;
                return;
            }
            CanonicalFormat.CopyBlock(dst, src, len);
            mode = ModeStored;
            stored = len;
        }

        public static CompressionError Compress(byte* src, long srcLen, byte* dst, long dstCap, out long written)
        {
            written = 0;
            if (srcLen < MinUncompressedSize || srcLen > MaxUncompressedSize) return CompressionError.SizeOutOfRange;
            if (dstCap < MaxCompressedSize(srcLen)) return CompressionError.OutputTooSmall;

            long blocks = BlockCountFor(srcLen);
            CanonicalFormat.WriteU32(dst, ECSave.SaveFormatConstants.MagicCompressed);
            dst[4] = AlgorithmLz4;
            CanonicalFormat.WriteU32(dst + 5, (uint)srcLen);
            CanonicalFormat.WriteU32(dst + 9, (uint)blocks);

            long op = HeaderSize;
            for (long b = 0; b < blocks; b++)
            {
                int len = BlockLength(srcLen, b);
                CompressBlock(src + b * BlockSize, len, dst + op + BlockHeaderSize, out byte mode, out int stored);
                dst[op] = mode;
                CanonicalFormat.WriteU32(dst + op + 1, (uint)stored);
                op += BlockHeaderSize + stored;
            }
            written = op;
            return CompressionError.None;
        }

        public static CompressionError TryParseHeader(byte* p, out CompressedHeader header)
        {
            header = default;
            if (CanonicalFormat.ReadU32(p) != ECSave.SaveFormatConstants.MagicCompressed) return CompressionError.BadMagic;
            header.Algorithm = p[4];
            header.UncompressedSize = CanonicalFormat.ReadU32(p + 5);
            header.BlockCount = CanonicalFormat.ReadU32(p + 9);
            if (header.Algorithm != AlgorithmLz4) return CompressionError.UnsupportedAlgorithm;
            if (header.UncompressedSize < MinUncompressedSize || header.UncompressedSize > MaxUncompressedSize) return CompressionError.SizeOutOfRange;
            if (header.BlockCount != BlockCountFor(header.UncompressedSize)) return CompressionError.BlockCountMismatch;
            return CompressionError.None;
        }

        public static CompressionError CheckBlock(in CompressedHeader header, long blockIndex, byte mode, uint storedSize)
        {
            if (blockIndex < 0 || blockIndex >= header.BlockCount) return CompressionError.BlockCountMismatch;
            long expected = BlockLength(header.UncompressedSize, blockIndex);
            if (mode == ModeStored) return storedSize == expected ? CompressionError.None : CompressionError.BadStoredSize;
            if (mode != ModeLz4) return CompressionError.BadBlockMode;
            if (storedSize == 0 || storedSize > expected + expected / MaxRatio + 16) return CompressionError.BadStoredSize;
            if (expected > (long)MaxRatio * storedSize) return CompressionError.RatioExceeded;
            return CompressionError.None;
        }

        public static CompressionError DecompressBlock(byte mode, byte* src, int storedSize, byte* dst, int dstLen)
        {
            if (mode == ModeStored)
            {
                if (storedSize != dstLen) return CompressionError.BadStoredSize;
                CanonicalFormat.CopyBlock(dst, src, dstLen);
                return CompressionError.None;
            }
            if (mode != ModeLz4) return CompressionError.BadBlockMode;
            return Lz4.Decompress(src, storedSize, dst, dstLen) ? CompressionError.None : CompressionError.DecodeFailed;
        }

        internal static CompressionError ValidateBlockAndReadPrefix(byte mode, byte* source, int storedSize,
            int decodedLength, byte* prefix, int prefixLength)
        {
            if (mode == ModeStored)
            {
                if (storedSize != decodedLength) return CompressionError.BadStoredSize;
                if (prefixLength != 0) CanonicalFormat.CopyBlock(prefix, source, prefixLength);
                return CompressionError.None;
            }
            if (mode != ModeLz4) return CompressionError.BadBlockMode;
            return Lz4.ValidateAndReadPrefix(source, storedSize, decodedLength, prefix, prefixLength)
                ? CompressionError.None : CompressionError.DecodeFailed;
        }

        public static CompressionError CheckTotals(in CompressedHeader header, long compressedTotal)
        {
            if (header.UncompressedSize > (long)MaxRatio * compressedTotal) return CompressionError.RatioExceeded;
            return CompressionError.None;
        }

        public static CompressionError Decompress(byte* src, long srcLen, byte* dst, long dstCap, out long produced)
        {
            produced = 0;
            if (srcLen < HeaderSize) return CompressionError.TruncatedInput;
            CompressionError e = TryParseHeader(src, out CompressedHeader h);
            if (e != CompressionError.None) return e;
            if (dstCap < h.UncompressedSize) return CompressionError.OutputTooSmall;

            long ip = HeaderSize;
            for (long b = 0; b < h.BlockCount; b++)
            {
                if (srcLen - ip < BlockHeaderSize) return CompressionError.TruncatedInput;
                byte mode = src[ip];
                uint stored = CanonicalFormat.ReadU32(src + ip + 1);
                e = CheckBlock(h, b, mode, stored);
                if (e != CompressionError.None) return e;
                ip += BlockHeaderSize;
                if (stored > srcLen - ip) return CompressionError.TruncatedInput;
                e = DecompressBlock(mode, src + ip, (int)stored, dst + b * BlockSize, BlockLength(h.UncompressedSize, b));
                if (e != CompressionError.None) return e;
                ip += stored;
            }
            if (ip != srcLen) return CompressionError.TrailingBytes;
            e = CheckTotals(h, ip);
            if (e != CompressionError.None) return e;
            produced = h.UncompressedSize;
            return CompressionError.None;
        }

        public static ECSave.StoredErrorCode ToErrorCode(CompressionError error)
        {
            switch (error)
            {
                case CompressionError.BadMagic: return ECSave.StoredErrorCode.BadMagic;
                case CompressionError.SizeOutOfRange:
                case CompressionError.RatioExceeded:
                    return ECSave.StoredErrorCode.LimitExceeded;
                case CompressionError.BlockCountMismatch:
                case CompressionError.BadStoredSize:
                case CompressionError.TrailingBytes:
                case CompressionError.TruncatedInput:
                    return ECSave.StoredErrorCode.BoundsExceeded;
                default:
                    return ECSave.StoredErrorCode.SectionMalformed;
            }
        }
    }
}
