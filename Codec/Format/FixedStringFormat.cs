using Unity.Collections;
using ECSave;

namespace ECSave.Codec.Format
{
    /// <summary>
    /// FixedString の正準形式（長さ ushort + Capacity バイト）。実処理は <see cref="FixedUtf8"/>。
    /// 注意：Unity.Collections の INativeList / IUTF8Bytes に依存するため、Unity でのコンパイル確認が必要（WP-11 の残り）。
    /// </summary>
    public static unsafe class FixedStringFormat
    {
        public static int CanonicalSize<T>() where T : unmanaged, INativeList<byte>, IUTF8Bytes
        {
            T probe = default;
            return 2 + probe.Capacity;
        }

        public static FixedResult WriteFixedString<T>(in T value, byte* destination)
            where T : unmanaged, INativeList<byte>, IUTF8Bytes
        {
            T copy = value;                                   // ローカルのコピー（スタック上）のポインタを使う
            return FixedUtf8.Write(copy.GetUnsafePtr(), copy.Length, copy.Capacity, destination);
        }

        public static FixedResult ReadFixedString<T>(byte* source, FixedValueRepairPolicy mode, out T value)
            where T : unmanaged, INativeList<byte>, IUTF8Bytes
        {
            T tmp = default;
            int capacity = tmp.Capacity;
            byte* buffer = stackalloc byte[capacity];
            FixedResult result = FixedUtf8.Read(source, capacity, mode, buffer, out int length);
            if (result != FixedResult.Invalid)
            {
                tmp.Length = length;                          // 先に長さ（終端のゼロも書かれる）
                byte* p = tmp.GetUnsafePtr();
                CanonicalFormat.CopyBlock(p, buffer, length); // 本体は length バイトだけ書く
            }
            value = tmp;
            return result;
        }
    }
}
