namespace ECSave.Schema
{
    /// <summary>リリース識別子（E-T18 2.4）：1〜64 文字、ASCII の英数字と . - _ + のみ。大文字小文字を区別し、完全一致で比較する。</summary>
    internal static class ReleaseIdentifier
    {
        public static bool IsValid(string s)
        {
            if (s == null || s.Length < 1 || s.Length > 64) return false;
            foreach (char c in s)
            {
                bool ok = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9')
                          || c == '.' || c == '-' || c == '_' || c == '+';
                if (!ok) return false;
            }
            return true;
        }
    }
}
