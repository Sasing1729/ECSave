namespace ECSave.Codec.Format
{
    public static unsafe class Lz4
    {
        public const int MinMatch = 4;
        public const int MaxOffset = 65535;
        private const int HashLog = 12;
        private const int HashSize = 1 << HashLog;
        private const int MfLimit = 12;
        private const int LastLiterals = 5;

        public static int CompressBound(int inputSize)
        {
            return inputSize + inputSize / 255 + 16;
        }

        public static int Compress(byte* src, int srcLen, byte* dst, int dstCap)
        {
            if (srcLen < 0 || dstCap < 0) return -1;
            int op = 0;
            int anchor = 0;

            if (srcLen > MfLimit)
            {
                int* table = stackalloc int[HashSize];
                for (int i = 0; i < HashSize; i++) table[i] = 0;

                int ip = 0;
                int mfLimit = srcLen - MfLimit;
                int matchLimit = srcLen - LastLiterals;
                while (ip < mfLimit)
                {
                    uint seq = Read32(src + ip);
                    int h = (int)((seq * 2654435761u) >> (32 - HashLog));
                    int refPos = table[h] - 1;
                    table[h] = ip + 1;

                    if (refPos >= 0 && ip - refPos <= MaxOffset && Read32(src + refPos) == seq)
                    {
                        int len = MinMatch;
                        while (ip + len < matchLimit && src[refPos + len] == src[ip + len]) len++;
                        if (!EmitSequence(src + anchor, ip - anchor, ip - refPos, len, dst, ref op, dstCap)) return -1;
                        ip += len;
                        anchor = ip;
                    }
                    else
                    {
                        ip++;
                    }
                }
            }

            if (!EmitLastLiterals(src + anchor, srcLen - anchor, dst, ref op, dstCap)) return -1;
            return op;
        }

        public static bool Decompress(byte* src, int srcLen, byte* dst, int dstLen) =>
            ReadBlock(src, srcLen, dst, dstLen, dstLen);

        internal static bool ValidateAndReadPrefix(byte* src, int srcLen, int decodedLength, byte* prefix, int prefixLength) =>
            ReadBlock(src, srcLen, prefix, decodedLength, prefixLength);

        private static bool ReadBlock(byte* src, int srcLen, byte* dst, int dstLen, int writeLimit)
        {
            if (srcLen <= 0 || dstLen < 0) return false;
            int ip = 0;
            int op = 0;
            while (true)
            {
                if (ip >= srcLen) return false;
                int token = src[ip++];

                long litLen = token >> 4;
                if (litLen == 15)
                {
                    while (true)
                    {
                        if (ip >= srcLen) return false;
                        int b = src[ip++];
                        litLen += b;
                        if (litLen > srcLen) return false;
                        if (b != 255) break;
                    }
                }
                if (litLen > srcLen - ip || litLen > dstLen - op) return false;
                int literalEnd = (int)(op + litLen);
                int writeEnd = literalEnd < writeLimit ? literalEnd : writeLimit;
                for (int row = op, source = ip; row < writeEnd; row++, source++) dst[row] = src[source];
                ip += (int)litLen;
                op = literalEnd;

                if (ip == srcLen) return op == dstLen;

                if (srcLen - ip < 2) return false;
                int offset = src[ip] | (src[ip + 1] << 8);
                ip += 2;
                if (offset == 0 || offset > op) return false;

                long matchLen = token & 15;
                if (matchLen == 15)
                {
                    while (true)
                    {
                        if (ip >= srcLen) return false;
                        int b = src[ip++];
                        matchLen += b;
                        if (matchLen > dstLen) return false;
                        if (b != 255) break;
                    }
                }
                matchLen += MinMatch;
                if (matchLen > dstLen - op) return false;
                int matchEnd = (int)(op + matchLen);
                writeEnd = matchEnd < writeLimit ? matchEnd : writeLimit;
                for (int row = op; row < writeEnd; row++) dst[row] = dst[row - offset];
                op = matchEnd;
            }
        }

        private static uint Read32(byte* p)
        {
            return (uint)p[0] | ((uint)p[1] << 8) | ((uint)p[2] << 16) | ((uint)p[3] << 24);
        }

        private static int ExtraBytes(int value)
        {
            return value >= 15 ? (value - 15) / 255 + 1 : 0;
        }

        private static void WriteExtra(byte* dst, ref int op, int value)
        {
            if (value < 15) return;
            int rest = value - 15;
            while (rest >= 255) { dst[op++] = 255; rest -= 255; }
            dst[op++] = (byte)rest;
        }

        private static bool EmitSequence(byte* literals, int litLen, int offset, int matchLen, byte* dst, ref int op, int cap)
        {
            int mlen = matchLen - MinMatch;
            long size = 1L + ExtraBytes(litLen) + litLen + 2 + ExtraBytes(mlen);
            if (op + size > cap) return false;

            dst[op++] = (byte)(((litLen < 15 ? litLen : 15) << 4) | (mlen < 15 ? mlen : 15));
            WriteExtra(dst, ref op, litLen);
            for (int i = 0; i < litLen; i++) dst[op + i] = literals[i];
            op += litLen;
            dst[op++] = (byte)offset;
            dst[op++] = (byte)(offset >> 8);
            WriteExtra(dst, ref op, mlen);
            return true;
        }

        private static bool EmitLastLiterals(byte* literals, int litLen, byte* dst, ref int op, int cap)
        {
            long size = 1L + ExtraBytes(litLen) + litLen;
            if (op + size > cap) return false;

            dst[op++] = (byte)((litLen < 15 ? litLen : 15) << 4);
            WriteExtra(dst, ref op, litLen);
            for (int i = 0; i < litLen; i++) dst[op + i] = literals[i];
            op += litLen;
            return true;
        }
    }
}
