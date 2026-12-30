using System.Globalization;
using System.Text;
using Newtonsoft.Json;

namespace VzAiStudio.Runtime.Pipeline
{
    /// <summary>
    /// JSON 非有限數（NaN／±Infinity）的唯一規則，工作站與產線 SDK 共用。
    /// 寫出：NaN 寫 null，±Infinity 寫成 double／float 能表示的最大有限值，讀的一方不必特別處理。
    /// 讀入：C++ 串流印出的 nan、-nan(ind)、inf、infinity 不是合法 JSON，解析前先換掉。
    /// </summary>
    internal static class VzJsonSafe
    {
        /// <summary>把原生 JSON 內不合法的非有限數換成 <paramref name="replacement"/>；字串內容不動，沒有這類數值時直接回傳原字串。</summary>
        internal static string Sanitize(string? json, string replacement = "0")
        {
            if (string.IsNullOrWhiteSpace(json))
                return "{}";
            string s = json!;
            StringBuilder? sb = null;
            int copied = 0;
            int i = 0;
            while (i < s.Length)
            {
                char c = s[i];
                if (c == '"')
                {
                    i++;
                    while (i < s.Length && s[i] != '"')
                        i += s[i] == '\\' ? 2 : 1;
                    i++;
                    continue;
                }
                if (c >= '0' && c <= '9')
                {
                    // 整段數字一次略過，避免把 1e5 的 e 當成文字。
                    while (i < s.Length && (char.IsLetterOrDigit(s[i]) || s[i] == '.' || s[i] == '+' || s[i] == '-'))
                        i++;
                    continue;
                }
                int word = c == '-' || c == '+' ? i + 1 : i;
                if (!IsNonFiniteWord(s, word))
                {
                    // true／false／null 等單字整個略過；其他符號只前進一格。
                    i++;
                    if (IsAsciiLetter(c))
                        while (i < s.Length && IsAsciiLetter(s[i]))
                            i++;
                    continue;
                }

                int end = word;
                while (end < s.Length && IsAsciiLetter(s[end]))
                    end++;
                if (end < s.Length && s[end] == '(')
                {
                    int close = s.IndexOf(')', end);
                    if (close > 0)
                        end = close + 1;
                }
                sb ??= new StringBuilder(s.Length);
                sb.Append(s, copied, i - copied).Append(replacement);
                copied = i = end;
            }
            return sb == null ? s : sb.Append(s, copied, s.Length - copied).ToString();
        }

        /// <summary>±Infinity 換成最大有限值；NaN 原樣回傳，由寫出端寫成 null。</summary>
        internal static double Clamp(double v) =>
            double.IsPositiveInfinity(v) ? double.MaxValue : double.IsNegativeInfinity(v) ? double.MinValue : v;

        /// <inheritdoc cref="Clamp(double)"/>
        internal static float Clamp(float v) =>
            float.IsPositiveInfinity(v) ? float.MaxValue : float.IsNegativeInfinity(v) ? float.MinValue : v;

        private static bool IsAsciiLetter(char c) => (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z');

        private static bool IsNonFiniteWord(string s, int at) =>
            at + 3 <= s.Length &&
            (string.Compare(s, at, "nan", 0, 3, StringComparison.OrdinalIgnoreCase) == 0 ||
             string.Compare(s, at, "inf", 0, 3, StringComparison.OrdinalIgnoreCase) == 0);
    }

    /// <summary>Newtonsoft 寫出浮點數時套用 <see cref="VzJsonSafe"/> 規則；讀取沿用預設行為。</summary>
    internal sealed class VzFiniteNumberConverter : JsonConverter
    {
        public override bool CanRead => false;

        public override bool CanConvert(Type objectType) =>
            objectType == typeof(double) || objectType == typeof(float) || objectType == typeof(double?) || objectType == typeof(float?);

        public override void WriteJson(JsonWriter writer, object? value, JsonSerializer serializer)
        {
            switch (value)
            {
                case double d when !double.IsNaN(d): writer.WriteValue(VzJsonSafe.Clamp(d)); break;
                case float f when !float.IsNaN(f): writer.WriteValue(VzJsonSafe.Clamp(f)); break;
                default: writer.WriteNull(); break;
            }
        }

        public override object? ReadJson(JsonReader reader, Type objectType, object? existingValue, JsonSerializer serializer) =>
            throw new NotSupportedException();
    }
}