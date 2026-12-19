using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using UnityEngine;

namespace CTT.Bot.Speech
{
    /// <summary>
    /// 페르소나 카드 + 기억 (persona_memory.py 와 같은 규칙).
    ///   ① 카드: 바뀌지 않는 설정 (speech_data.json 의 personas)
    ///   ② 기억: 봇이 "지어내서 말한 것"도 바로 사실로 저장 (write-back) → 다음에 같은 걸 물으면 같은 대답
    ///   ③ 유효기간: permanent(형제·고향) / day(오늘 먹은 것) / match(이번 판)
    /// 기억 파일: (PC 마다) persistentDataPath/SpeechAI/memory/&lt;id&gt;.json — 지우면 카드 내용으로 다시 시작한다.
    /// </summary>
    public class MemoryItem
    {
        public string text, scope, date, match, source;
        public double importance, t;

        public Dictionary<string, object> ToJson()
        {
            return new Dictionary<string, object>
            {
                { "text", text }, { "scope", scope }, { "importance", importance }, { "date", date }, { "match", match }, { "source", source }, { "t", t },
            };
        }

        public static MemoryItem FromJson(Dictionary<string, object> d)
        {
            return new MemoryItem
            {
                text = MiniJson.S(d, "text"), scope = MiniJson.S(d, "scope", "permanent"), importance = MiniJson.N(d, "importance", 0.5),
                date = MiniJson.S(d, "date"), match = MiniJson.S(d, "match"), source = MiniJson.S(d, "source", "said"), t = MiniJson.N(d, "t", Now()),
            };
        }

        public static double Now() { return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0; }
    }

    public class MemoryStore
    {
        public const int MaxNewFacts = 2;        // 한 번 대답에 저장할 새 사실 최대 개수 (쓰레기 쌓임 방지)
        public const int MaxFactChars = 60;
        public const double Similar = 0.8;       // 이 이상 비슷하면 같은 사실로 보고 저장 안 함
        public const int RagTopK = 6;            // 한 번에 프롬프트에 넣을 기억 수
        const double WRel = 1.0, WRec = 0.3, WImp = 0.3;
        static readonly string[] Scopes = { "permanent", "day", "match" };

        static readonly Dictionary<string, MemoryStore> stores = new Dictionary<string, MemoryStore>();
        public static MemoryStore Get(string personaId)
        {
            MemoryStore s;
            if (!stores.TryGetValue(personaId, out s)) stores[personaId] = s = new MemoryStore(SpeechData.Card(personaId));
            return s;
        }

        public static string MemoryDir { get { return Path.Combine(Application.persistentDataPath, "SpeechAI", "memory"); } }

        readonly Dictionary<string, object> card;
        public readonly string pid;
        readonly string path;
        public List<MemoryItem> items;

        MemoryStore(Dictionary<string, object> card)
        {
            this.card = card;
            pid = MiniJson.S(card, "id");
            path = Path.Combine(MemoryDir, pid + ".json");
            items = Load();
        }

        List<MemoryItem> Seed()
        {
            double now = MemoryItem.Now();
            var o = new List<MemoryItem>();
            var life = MiniJson.L(card, "life_memory");
            if (life != null)
                foreach (var x in life)
                {
                    var m = x as Dictionary<string, object>;
                    if (m == null) continue;
                    o.Add(new MemoryItem
                    {
                        text = MiniJson.S(m, "text"), scope = MiniJson.S(m, "scope", "permanent"), importance = MiniJson.N(m, "importance", 0.5),
                        date = "", match = "", source = "card", t = now,
                    });
                }
            return o;
        }

        List<MemoryItem> Load()
        {
            if (File.Exists(path))
            {
                try
                {
                    var l = MiniJson.Parse(File.ReadAllText(path, Encoding.UTF8)) as List<object>;
                    if (l != null)
                    {
                        var o = new List<MemoryItem>();
                        foreach (var x in l) { var d = x as Dictionary<string, object>; if (d != null) o.Add(MemoryItem.FromJson(d)); }
                        return o;
                    }
                }
                catch (Exception e) { Debug.LogWarning("[Memory] " + path + " 읽기 실패 → 카드로 다시 시작: " + e.Message); }
            }
            items = Seed();
            Save();
            return items;
        }

        public void Save()
        {
            try
            {
                Directory.CreateDirectory(MemoryDir);
                string tmp = path + ".tmp";
                File.WriteAllText(tmp, MiniJson.Serialize(items.Select(m => (object)m.ToJson()).ToList(), true), new UTF8Encoding(false));
                if (File.Exists(path)) File.Delete(path);   // 쓰다가 꺼져도 원본이 깨지지 않게 임시 파일에 먼저 쓴다
                File.Move(tmp, path);
            }
            catch (Exception e) { Debug.LogWarning("[Memory] 저장 실패: " + e.Message); }
        }

        public void Reset() { items = Seed(); Save(); }

        /// <summary>지금 유효한 기억</summary>
        public List<MemoryItem> Valid(string today, string matchId)
        {
            var o = new List<MemoryItem>();
            foreach (var m in items)
                if (m.scope == "permanent" || (m.scope == "day" && m.date == today) || (m.scope == "match" && !string.IsNullOrEmpty(matchId) && m.match == matchId))
                    o.Add(m);
            return o;
        }

        /// <summary>
        /// RAG 검색: 질문과 관련 있는 기억만 고른다.
        /// 점수 = 관련도 × 1.0 + 최근성 × 0.3 + 중요도 × 0.3 (Generative Agents, Park et al. 2023 방식)
        ///   관련도: 글자 2개 묶음(bigram) 겹침 + 주제 사전 / 최근성: 말한 기억은 반감기 약 1일, 카드 기억은 0.5 / 중요도: 카드 값, 말한 기억 0.5
        /// </summary>
        public List<MemoryItem> Retrieve(string query, string today, string matchId, int k = RagTopK)
        {
            var cand = Valid(today, matchId);
            if (string.IsNullOrWhiteSpace(query) || cand.Count <= k) return cand;
            var q = PersonaText.Bigrams(query);
            double now = MemoryItem.Now();
            return cand.Select(m =>
                {
                    double rel = PersonaText.Overlap(q, PersonaText.Bigrams(m.text));
                    double rec = m.source == "card" ? 0.5 : Math.Pow(0.5, (now - m.t) / 86400.0);
                    return new KeyValuePair<double, MemoryItem>(WRel * rel + WRec * rec + WImp * m.importance, m);
                })
                .OrderByDescending(x => x.Key)   // 같은 점수면 원래 순서 유지
                .Take(k).Select(x => x.Value).ToList();
        }

        /// <summary>write-back: 봇이 새로 지어낸 사실 저장. 실제로 저장된 것만 돌려준다 (중복·게임 사실은 걸러짐)</summary>
        public List<MemoryItem> AddFacts(List<KeyValuePair<string, string>> facts, string today, string matchId)
        {
            var added = new List<MemoryItem>();
            if (facts == null) return added;
            var current = Valid(today, matchId);
            var gameWords = SpeechData.List("game_words");
            foreach (var f in facts.Take(MaxNewFacts))
            {
                string text = (f.Key ?? "").Trim();
                if (text.Length > MaxFactChars) text = text.Substring(0, MaxFactChars);
                if (text.Length == 0) continue;
                string scope = Array.IndexOf(Scopes, f.Value) >= 0 ? f.Value : "day";
                if (scope == "match" && string.IsNullOrEmpty(matchId)) scope = "day";
                if (gameWords.Any(w => text.Contains(w)))
                {
                    // 게임 상황은 "이번 판" 기억으로만. 판 id 가 없으면 아예 저장 안 함 (다음 판으로 새면 안 됨)
                    if (string.IsNullOrEmpty(matchId)) continue;
                    scope = "match";
                }
                string n = PersonaText.Norm(text);
                if (current.Concat(added).Any(m => PersonaText.Ratio(n, PersonaText.Norm(m.text)) >= Similar)) continue;
                var item = new MemoryItem
                {
                    text = text, scope = scope, importance = 0.5, date = scope == "day" ? today : "", match = scope == "match" ? matchId : "",
                    source = "said", t = MemoryItem.Now(),
                };
                items.Add(item);
                added.Add(item);
            }
            if (added.Count > 0)
            {
                Save();
                Debug.Log("[Memory] " + pid + " +" + added.Count + ": " + string.Join(" / ", added.Select(a => "(" + a.scope + ") " + a.text)));
            }
            return added;
        }
    }

    public static class PersonaText
    {
        static readonly Regex Word = new Regex("[가-힣A-Za-z0-9]+");
        static readonly Regex NormRe = new Regex("[\\s.,!?~…'\"]");
        static List<KeyValuePair<string, string[]>> topics;
        static HashSet<string> stop;

        public static string Today() { return DateTime.Now.ToString("yyyy-MM-dd"); }

        public static string Norm(string s) { return NormRe.Replace(s ?? "", ""); }

        /// <summary>'저녁 뭐 먹었어?' → {'저녁', '먹었', '었어', '#음식'} — 띄어쓰기·문장부호 무시, 주제 표시 추가</summary>
        public static HashSet<string> Bigrams(string text)
        {
            if (topics == null)
            {
                topics = new List<KeyValuePair<string, string[]>>();
                foreach (var kv in SpeechData.Map("topics"))
                    topics.Add(new KeyValuePair<string, string[]>(kv.Key, (kv.Value ?? "").ToString().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries)));
                stop = new HashSet<string>(SpeechData.List("stop"));
            }
            text = text ?? "";
            var o = new HashSet<string>();
            foreach (var t in topics) if (t.Value.Any(k => text.Contains(k))) o.Add("#" + t.Key);
            foreach (Match m in Word.Matches(text))
            {
                string w = m.Value;
                if (w.Length == 1) { if (!stop.Contains(w)) o.Add(w); }
                else for (int i = 0; i < w.Length - 1; i++) o.Add(w.Substring(i, 2));
            }
            return o;
        }

        /// <summary>질문 bigram 중 기억에 있는 비율 (0~1)</summary>
        public static double Overlap(HashSet<string> q, HashSet<string> d)
        {
            if (q.Count == 0) return 0;
            int n = 0;
            foreach (var x in q) if (d.Contains(x)) n++;
            return (double)n / q.Count;
        }

        /// <summary>두 글의 비슷한 정도 0~1 (파이썬 difflib.SequenceMatcher.ratio 와 같은 방식: 가장 긴 공통 부분을 찾고 좌우를 다시 찾는다)</summary>
        public static double Ratio(string a, string b)
        {
            int total = a.Length + b.Length;
            if (total == 0) return 1.0;
            return 2.0 * Matches(a, 0, a.Length, b, 0, b.Length) / total;
        }

        static int Matches(string a, int alo, int ahi, string b, int blo, int bhi)
        {
            if (alo >= ahi || blo >= bhi) return 0;
            int besti = alo, bestj = blo, best = 0;
            var prev = new int[bhi - blo + 1];
            var cur = new int[bhi - blo + 1];
            for (int i = alo; i < ahi; i++)
            {
                for (int j = blo; j < bhi; j++)
                {
                    int k = a[i] == b[j] ? prev[j - blo] + 1 : 0;
                    cur[j - blo + 1] = k;
                    if (k > best) { best = k; besti = i - k + 1; bestj = j - k + 1; }
                }
                var tmp = prev; prev = cur; cur = tmp;
                Array.Clear(cur, 0, cur.Length);
            }
            if (best == 0) return 0;
            return best + Matches(a, alo, besti, b, blo, bestj) + Matches(a, besti + best, ahi, b, bestj + best, bhi);
        }

        static string Join(Dictionary<string, object> d, string key) { return string.Join(", ", MiniJson.Strings(d, key)); }

        public static string PersonaBlock(Dictionary<string, object> card)
        {
            var sp = MiniJson.O(card, "speech");
            string g = MiniJson.S(card, "gender");
            string gender = g == "남" ? "남자" : g == "여" ? "여자" : g;
            var sb = new StringBuilder();
            sb.Append("[너는 이 사람이다 — 이 사람으로서 말해라]\n");
            sb.Append("이름 ").Append(MiniJson.S(card, "name")).Append(", ").Append(MiniJson.S(card, "age")).Append("살 ").Append(gender).Append(". ").Append(MiniJson.S(card, "job")).Append(".\n");
            sb.Append("사는 곳: ").Append(MiniJson.S(card, "home")).Append(" (고향 ").Append(MiniJson.S(card, "hometown")).Append(")\n");
            sb.Append("성격: ").Append(Join(card, "personality")).Append('\n');
            sb.Append("말투: ").Append(MiniJson.S(sp, "register", "반말")).Append(". ").Append(MiniJson.S(sp, "sentence_len")).Append('\n');
            sb.Append("말버릇(가끔만): ").Append(Join(sp, "catchphrases")).Append('\n');
            sb.Append("좋아하는 것: ").Append(Join(card, "likes")).Append(" / 싫어하는 것: ").Append(Join(card, "dislikes")).Append('\n');
            sb.Append("게임 스타일: ").Append(MiniJson.S(card, "play_style"));
            return sb.ToString();
        }

        public static string MemoryBlock(List<MemoryItem> items)
        {
            if (items == null || items.Count == 0) return "[내 기억]\n(없음)";
            var sb = new StringBuilder("[내 기억 — 이미 일어난 사실이다. 이것과 다르게 말하면 절대 안 된다]");
            foreach (var m in items)
            {
                string label = m.scope == "permanent" ? "항상" : m.scope == "day" ? "오늘" : m.scope == "match" ? "이번 판" : "?";
                sb.Append("\n- (").Append(label).Append(") ").Append(m.text);
            }
            return sb.ToString();
        }
    }
}
