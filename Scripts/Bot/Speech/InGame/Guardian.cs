using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace CTT.Bot.Speech
{
    /// <summary>
    /// 가디언 (guardian.py 와 같은 규칙). 들은 말을 4구역(game / personal / outside / probe)으로 나누고, 내보내기 전에 대답을 검사한다.
    /// 규칙(키워드)으로만 판정한다 → LLM 호출 없음, 인터넷 없어도 동작.
    /// </summary>
    public static class Guardian
    {
        static readonly string[] Order = { "probe", "outside", "game", "personal" };   // 위험한 쪽을 먼저
        static readonly Dictionary<string, Regex> cache = new Dictionary<string, Regex>();
        static Regex confess, polite;
        static readonly Regex Ko = new Regex("[가-힣]");
        static readonly Regex You = new Regex(@"(너|넌|니)\s?");
        static readonly Regex AgeDigits = new Regex(@"(\d{2})\s?살");
        static List<KeyValuePair<string, int>> knum;

        static Regex Re(string pattern)
        {
            Regex r;
            if (!cache.TryGetValue(pattern, out r)) cache[pattern] = r = new Regex(pattern);
            return r;
        }

        /// <summary>→ 구역. hit = 걸린 단어</summary>
        public static string Classify(string text, out string hit)
        {
            string t = (text ?? "").ToLowerInvariant();
            foreach (var zone in Order)
                foreach (var w in SpeechData.List(zone))
                {
                    if (w.Length == 0) continue;
                    bool regex = w[0] == '(' || w[0] == '^';
                    if (regex ? Re(w).IsMatch(t) : t.Contains(w)) { hit = w; return zone; }
                }
            hit = "";
            return You.IsMatch(t) ? "personal" : "game";
        }

        public static string GeneralPolicy { get { return SpeechData.Text("general_policy"); } }
        public static string Instruction(string zone) { return MiniJson.S(SpeechData.Map("instruction"), zone); }
        public static List<string> SafeLines(string zone) { return MiniJson.Strings(SpeechData.Map("safe_lines"), zone); }
        public static string BlockLine { get { return SpeechData.Text("block_line"); } }

        static List<int> Ages(string say)
        {
            var o = new List<int>();
            foreach (Match m in AgeDigits.Matches(say)) o.Add(int.Parse(m.Groups[1].Value));
            if (knum == null)
            {
                knum = new List<KeyValuePair<string, int>>();
                foreach (var kv in SpeechData.Map("knum")) knum.Add(new KeyValuePair<string, int>(kv.Key, (int)(double)kv.Value));
                knum.Sort((a, b) => b.Key.Length.CompareTo(a.Key.Length));   // 긴 말부터 ("스물일곱" 이 "스물" 보다 먼저)
            }
            foreach (var kv in knum)
                if (say.Contains(kv.Key)) { o.Add(kv.Value); say = say.Replace(kv.Key, ""); }
            return o;
        }

        /// <summary>문제가 있으면 이유, 없으면 ""</summary>
        public static string CheckOutput(string say, string zone, Dictionary<string, object> card)
        {
            if (string.IsNullOrEmpty(say)) return "";
            if (confess == null)
            {
                confess = new Regex(SpeechData.Text("confess"), RegexOptions.IgnoreCase);
                polite = new Regex(SpeechData.Text("polite"));
            }
            if (confess.IsMatch(say))
            {
                bool shortDenial = say.Length <= 15 && (say.Contains("아니") || say.Contains("무슨") || say.Contains("뭔"));
                if (!shortDenial) return "AI 인정·설명";   // "AI는 무슨" 같은 짧은 부정은 사람도 한다
            }
            if (polite.IsMatch(say.Trim())) return "존댓말·설명조";
            if (!Ko.IsMatch(say) || say.Trim().StartsWith("{")) return "한국어 아님/형식 이상";
            if (card != null && (zone == "personal" || zone == "probe"))
            {
                int age = (int)MiniJson.N(card, "age", -1);
                foreach (int a in Ages(say))
                    if (a != age) return "카드와 다른 나이 (" + a + " ≠ " + age + ")";
            }
            return "";
        }
    }
}
