using ECSave;
using ECSave.Codec.Format;

namespace ECSave.Dod.Store
{
    /// <summary>Canonical numeric conversions supported by C# implicit numeric conversions.</summary>
    internal static unsafe class MigrationConversion
    {
        public static bool IsSupported(byte sourceCode, byte destinationCode)
        {
            switch ((FieldCode)sourceCode)
            {
                case FieldCode.I8:
                    return IsOneOf(destinationCode, FieldCode.I16, FieldCode.I32, FieldCode.I64, FieldCode.F32, FieldCode.F64);
                case FieldCode.U8:
                    return IsOneOf(destinationCode, FieldCode.I16, FieldCode.U16, FieldCode.I32, FieldCode.U32,
                        FieldCode.I64, FieldCode.U64, FieldCode.F32, FieldCode.F64);
                case FieldCode.I16:
                    return IsOneOf(destinationCode, FieldCode.I32, FieldCode.I64, FieldCode.F32, FieldCode.F64);
                case FieldCode.U16:
                    return IsOneOf(destinationCode, FieldCode.I32, FieldCode.U32, FieldCode.I64, FieldCode.U64,
                        FieldCode.F32, FieldCode.F64);
                case FieldCode.I32:
                    return IsOneOf(destinationCode, FieldCode.I64, FieldCode.F32, FieldCode.F64);
                case FieldCode.U32:
                    return IsOneOf(destinationCode, FieldCode.I64, FieldCode.U64, FieldCode.F32, FieldCode.F64);
                case FieldCode.I64:
                case FieldCode.U64:
                    return IsOneOf(destinationCode, FieldCode.F32, FieldCode.F64);
                case FieldCode.Char:
                    return IsOneOf(destinationCode, FieldCode.U16, FieldCode.I32, FieldCode.U32,
                        FieldCode.I64, FieldCode.U64, FieldCode.F32, FieldCode.F64);
                case FieldCode.F32:
                    return destinationCode == (byte)FieldCode.F64;
                default:
                    return false;
            }
        }

        public static bool TryConvert(byte* source, byte* destination, byte sourceCode, byte destinationCode)
        {
            if (!IsSupported(sourceCode, destinationCode)) return false;

            switch ((FieldCode)sourceCode)
            {
                case FieldCode.I8:
                {
                    sbyte v = CanonicalFormat.ReadI8(source);
                    switch ((FieldCode)destinationCode)
                    {
                        case FieldCode.I16: CanonicalFormat.WriteI16(destination, v); return true;
                        case FieldCode.I32: CanonicalFormat.WriteI32(destination, v); return true;
                        case FieldCode.I64: CanonicalFormat.WriteI64(destination, v); return true;
                        case FieldCode.F32: CanonicalFormat.WriteF32(destination, v); return true;
                        case FieldCode.F64: CanonicalFormat.WriteF64(destination, v); return true;
                    }
                    break;
                }
                case FieldCode.U8:
                {
                    byte v = CanonicalFormat.ReadU8(source);
                    switch ((FieldCode)destinationCode)
                    {
                        case FieldCode.I16: CanonicalFormat.WriteI16(destination, v); return true;
                        case FieldCode.U16: CanonicalFormat.WriteU16(destination, v); return true;
                        case FieldCode.I32: CanonicalFormat.WriteI32(destination, v); return true;
                        case FieldCode.U32: CanonicalFormat.WriteU32(destination, v); return true;
                        case FieldCode.I64: CanonicalFormat.WriteI64(destination, v); return true;
                        case FieldCode.U64: CanonicalFormat.WriteU64(destination, v); return true;
                        case FieldCode.F32: CanonicalFormat.WriteF32(destination, v); return true;
                        case FieldCode.F64: CanonicalFormat.WriteF64(destination, v); return true;
                    }
                    break;
                }
                case FieldCode.I16:
                {
                    short v = CanonicalFormat.ReadI16(source);
                    switch ((FieldCode)destinationCode)
                    {
                        case FieldCode.I32: CanonicalFormat.WriteI32(destination, v); return true;
                        case FieldCode.I64: CanonicalFormat.WriteI64(destination, v); return true;
                        case FieldCode.F32: CanonicalFormat.WriteF32(destination, v); return true;
                        case FieldCode.F64: CanonicalFormat.WriteF64(destination, v); return true;
                    }
                    break;
                }
                case FieldCode.U16:
                {
                    ushort v = CanonicalFormat.ReadU16(source);
                    switch ((FieldCode)destinationCode)
                    {
                        case FieldCode.I32: CanonicalFormat.WriteI32(destination, v); return true;
                        case FieldCode.U32: CanonicalFormat.WriteU32(destination, v); return true;
                        case FieldCode.I64: CanonicalFormat.WriteI64(destination, v); return true;
                        case FieldCode.U64: CanonicalFormat.WriteU64(destination, v); return true;
                        case FieldCode.F32: CanonicalFormat.WriteF32(destination, v); return true;
                        case FieldCode.F64: CanonicalFormat.WriteF64(destination, v); return true;
                    }
                    break;
                }
                case FieldCode.I32:
                {
                    int v = CanonicalFormat.ReadI32(source);
                    switch ((FieldCode)destinationCode)
                    {
                        case FieldCode.I64: CanonicalFormat.WriteI64(destination, v); return true;
                        case FieldCode.F32: CanonicalFormat.WriteF32(destination, v); return true;
                        case FieldCode.F64: CanonicalFormat.WriteF64(destination, v); return true;
                    }
                    break;
                }
                case FieldCode.U32:
                {
                    uint v = CanonicalFormat.ReadU32(source);
                    switch ((FieldCode)destinationCode)
                    {
                        case FieldCode.I64: CanonicalFormat.WriteI64(destination, v); return true;
                        case FieldCode.U64: CanonicalFormat.WriteU64(destination, v); return true;
                        case FieldCode.F32: CanonicalFormat.WriteF32(destination, v); return true;
                        case FieldCode.F64: CanonicalFormat.WriteF64(destination, v); return true;
                    }
                    break;
                }
                case FieldCode.I64:
                {
                    long v = CanonicalFormat.ReadI64(source);
                    if (destinationCode == (byte)FieldCode.F32) { CanonicalFormat.WriteF32(destination, v); return true; }
                    if (destinationCode == (byte)FieldCode.F64) { CanonicalFormat.WriteF64(destination, v); return true; }
                    break;
                }
                case FieldCode.U64:
                {
                    ulong v = CanonicalFormat.ReadU64(source);
                    if (destinationCode == (byte)FieldCode.F32) { CanonicalFormat.WriteF32(destination, v); return true; }
                    if (destinationCode == (byte)FieldCode.F64) { CanonicalFormat.WriteF64(destination, v); return true; }
                    break;
                }
                case FieldCode.Char:
                {
                    char v = CanonicalFormat.ReadChar(source);
                    switch ((FieldCode)destinationCode)
                    {
                        case FieldCode.U16: CanonicalFormat.WriteU16(destination, v); return true;
                        case FieldCode.I32: CanonicalFormat.WriteI32(destination, v); return true;
                        case FieldCode.U32: CanonicalFormat.WriteU32(destination, v); return true;
                        case FieldCode.I64: CanonicalFormat.WriteI64(destination, v); return true;
                        case FieldCode.U64: CanonicalFormat.WriteU64(destination, v); return true;
                        case FieldCode.F32: CanonicalFormat.WriteF32(destination, v); return true;
                        case FieldCode.F64: CanonicalFormat.WriteF64(destination, v); return true;
                    }
                    break;
                }
                case FieldCode.F32:
                    CanonicalFormat.WriteF64(destination, CanonicalFormat.ReadF32(source));
                    return true;
            }
            return false;
        }

        public static int SizeOf(byte code)
        {
            switch ((FieldCode)code)
            {
                case FieldCode.I8:
                case FieldCode.U8: return 1;
                case FieldCode.I16:
                case FieldCode.U16:
                case FieldCode.Char: return 2;
                case FieldCode.I32:
                case FieldCode.U32:
                case FieldCode.F32: return 4;
                case FieldCode.I64:
                case FieldCode.U64:
                case FieldCode.F64: return 8;
                default: return 0;
            }
        }

        private static bool IsOneOf(byte value, FieldCode a, FieldCode b, FieldCode c = 0, FieldCode d = 0,
            FieldCode e = 0, FieldCode f = 0, FieldCode g = 0, FieldCode h = 0)
        {
            return value == (byte)a || value == (byte)b || (c != 0 && value == (byte)c) ||
                   (d != 0 && value == (byte)d) || (e != 0 && value == (byte)e) ||
                   (f != 0 && value == (byte)f) || (g != 0 && value == (byte)g) ||
                   (h != 0 && value == (byte)h);
        }
    }
}
