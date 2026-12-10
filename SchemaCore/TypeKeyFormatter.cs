using System.Globalization;

namespace ECSave.Schema
{
    /// <summary>TypeKey の表記：0x 付き 16 桁の 16 進数（大文字）。E-T18 2.9。</summary>
    internal static class TypeKeyFormatter
    {
        public static string Format(ulong typeKey) => "0x" + typeKey.ToString("X16", CultureInfo.InvariantCulture);

        public static bool TryParse(string text, out ulong typeKey)
        {
            typeKey = 0;
            if (text == null || text.Length != 18 || text[0] != '0' || (text[1] != 'x' && text[1] != 'X')) return false;
            for (int i = 2; i < 18; i++)
            {
                char c = text[i];
                bool hex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
                if (!hex) return false;
            }
            return ulong.TryParse(text.Substring(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out typeKey);
        }
    }
}
