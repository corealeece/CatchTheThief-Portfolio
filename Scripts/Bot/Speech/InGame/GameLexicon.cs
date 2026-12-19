using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace CTT.Bot.Speech
{
    /// <summary>TTS 직전에 숫자·기호를 "읽는 소리" 그대로의 한글로 바꾼다 (game_lexicon.py speakable 과 같은 규칙)</summary>
    public static class GameLexicon
    {
        static readonly string[] Native = { "", "한", "두", "세", "네", "다섯", "여섯", "일곱", "여덟", "아홉" };
        static readonly Dictionary<int, string> NativeTens = new Dictionary<int, string>
            { { 10, "열" }, { 20, "스물" }, { 30, "서른" }, { 40, "마흔" }, { 50, "쉰" }, { 60, "예순" }, { 70, "일흔" }, { 80, "여든" }, { 90, "아흔" } };
        const string SinoDigits = "영일이삼사오육칠팔구";
        const string NativeUnits = "개|명|마리|대|살|시|군데|발|판|바퀴";
        const string SinoUnits = "초|분|미터|m|층|일|년|월|원|등|점|킬로|퍼센트";

        static readonly Regex ReNth = new Regex(@"(\d+)\s*번째");
        static readonly Regex ReNo = new Regex(@"(\d+)\s*번");
        static readonly Regex ReNative = new Regex(@"(\d+)\s*(" + NativeUnits + ")");
        static readonly Regex ReSino = new Regex(@"(\d+)\s*(" + SinoUnits + ")");
        static readonly Regex ReDigits = new Regex(@"\d+");

        public static string Sino(long n)
        {
            if (n == 0) return "영";
            string o = "";
            long[] units = { 10000, 1000, 100, 10 };
            string[] names = { "만", "천", "백", "십" };
            for (int k = 0; k < units.Length; k++)
            {
                long d = n / units[k];
                n %= units[k];
                if (d == 0) continue;
                if (units[k] == 10000) o += Sino(d) + names[k];
                else o += (d == 1 ? "" : SinoDigits[(int)d].ToString()) + names[k];
            }
            if (n > 0) o += SinoDigits[(int)n];
            return o;
        }

        public static string NativeNum(long n)
        {
            if (n < 1 || n > 99) return Sino(n);
            int t = (int)(n / 10), o = (int)(n % 10);
            string s = "";
            if (t > 0) NativeTens.TryGetValue(t * 10, out s);
            if (t == 2 && o == 0) s = "스무";
            return (s ?? "") + Native[o];
        }

        static long Num(string digits) { long v; return long.TryParse(digits, out v) ? v : 0; }

        public static string Speakable(string text)
        {
            if (string.IsNullOrEmpty(text)) return text;
            string t = text.Replace("%", "퍼센트");
            t = ReNth.Replace(t, m => NativeNum(Num(m.Groups[1].Value)) + " 번째");
            t = ReNo.Replace(t, m => Sino(Num(m.Groups[1].Value)) + " 번");
            t = ReNative.Replace(t, m => NativeNum(Num(m.Groups[1].Value)) + " " + m.Groups[2].Value);
            t = ReSino.Replace(t, m => Sino(Num(m.Groups[1].Value)) + " " + m.Groups[2].Value);
            t = ReDigits.Replace(t, m => Sino(Num(m.Value)));
            return t;
        }
    }
}
