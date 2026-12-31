using System.Runtime.InteropServices;

namespace GlideKey
{
    static class ChineseConverter
    {
        const uint LCMAP_SIMPLIFIED_CHINESE = 0x02000000u;
        const uint LCMAP_TRADITIONAL_CHINESE = 0x04000000u;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern int LCMapStringEx(
            string lpLocaleName,
            uint dwMapFlags,
            string lpSrcStr,
            int cchSrc,
            [Out] char[] lpDestStr,
            int cchDest,
            IntPtr lpVersionInformation,
            IntPtr lpReserved,
            IntPtr sortHandle);

        public static string ToSimplified(string text) => Map(text, "zh-CN", LCMAP_SIMPLIFIED_CHINESE);

        public static string ToTraditional(string text) => Map(text, "zh-TW", LCMAP_TRADITIONAL_CHINESE);

        public static string Convert(string text, bool toSimplified)
            => toSimplified ? ToSimplified(text) : ToTraditional(text);

        static string Map(string text, string locale, uint flags)
        {
            if (string.IsNullOrEmpty(text)) return "";
            int len = LCMapStringEx(locale, flags, text, text.Length, null, 0, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            if (len <= 0) return text;
            var buf = new char[len];
            int written = LCMapStringEx(locale, flags, text, text.Length, buf, len, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            return written > 0 ? new string(buf, 0, written) : text;
        }
    }
}
