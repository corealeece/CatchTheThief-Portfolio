using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace CTT.Bot.Speech
{
    /// <summary>
    /// 상황(+들은 말) → 대사. 파이썬 server.py 의 /reply 를 게임 안으로 옮긴 것 (같은 프롬프트, 같은 순서).
    ///   AS-IS : 프롬프트만
    ///   TO-BE : 페르소나 카드 + 관련 기억(RAG) + 기억 규칙 + 가디언 규칙 → LLM → 가디언 출력 검사(걸리면 한 번 다시, 또 걸리면 안전한 한마디) → 새 사실 저장
    /// LLM 은 Gemini 를 직접 부른다. 연달아 실패하면 잠시 쉬고, 그동안은 비상 대사로 넘긴다 (봇이 굳지 않게).
    /// </summary>
    public static class InGameDialogue
    {
        /// <summary>(예전) 모델마다 이 시간 안에 안 오면 포기. 11/25 v2부터는 HedgeSec·LlmTotalSec 를 쓴다</summary>
        public static float LlmTimeoutSec = 5f;
        /// <summary>11/26: 짧은 지시문(system_prompt_compact) + 대답 형식 고정(responseSchema, say 를 맨 앞에). 안 쓰는 칸(quickChatId·reason·zone)을 빼서 생성할 글자가 줄어든다</summary>
        public static bool CompactPrompt = false;   // 11/26 시험: 속도 차이 없음(중앙값 같음), 지시 알아듣기는 원래 지시문이 조금 나음 → 끔
        /// <summary>11/26: 대답을 흘려받는다(streamGenerateContent). say 가 다 나오면 바로 알려 줘서(onEarlySay) 나머지를 받는 동안 목소리를 미리 만든다</summary>
        public static bool Streaming = false;   // 11/26 시험: 대사가 0.1초 먼저 나오는 정도 (대답이 짧아서 생성 시간은 원래 짧다) → 끔. 켜려면 CompactPrompt 도 켠다 (say 가 맨 앞이어야 효과)
        // 연달아 3번 실패하면 이 시간 동안은 부르지 않는다. 파이썬 서버는 120초였는데(로컬 LLM 이 대신했다),
        // 게임 안에서는 대신할 게 없어서 그동안 전부 비상 대사가 된다 → 짧게 (11/25: 503·시간 초과 뒤 2분 내내 "잘 안 들렸어"만 했다)
        const float GeminiRestSec = 20f;
        const int FailsBeforeRest = 3;

        // "생각 끄기" 설정: 모델 계열마다 받는 모양이 달라서, 거부당하면 한 칸씩 내려간다 (마지막 = 설정 없음)
        static readonly string[][] ThinkLadder = { new[] { "thinkingLevel", "minimal" }, new[] { "thinkingLevel", "low" }, new[] { "thinkingBudget", "0" }, null };
        static int thinkStep;
        static float geminiDownUntil = -1f;
        static int failStreak;
        public static string LastError { get; private set; } = "";

        // 대사 → 감정. /reply 가 고른 감정을 기억해 두었다가 그 대사를 말할 때(Gemini TTS) 꺼내 쓴다
        static readonly Dictionary<string, string> toneByText = new Dictionary<string, string>();
        static readonly Queue<string> toneOrder = new Queue<string>();

        public static string ToneOf(string text)
        {
            string t;
            return text != null && toneByText.TryGetValue(text, out t) ? t : "평범";
        }

        static void RememberTone(string text, string tone)
        {
            if (!toneByText.ContainsKey(text)) toneOrder.Enqueue(text);
            toneByText[text] = tone;
            while (toneOrder.Count > 100) toneByText.Remove(toneOrder.Dequeue());   // 오래된 것부터 버린다
        }

        /// <summary>후처리 — 프롬프트만으로는 100% 안 막힌다 (길이 자르기, 느낌표 정리)</summary>
        public static string CleanSay(string text)
        {
            int max = SpeechData.Int("max_say_chars", 40);
            text = (text ?? "").Trim().Trim('"').Replace("\n", " ");
            while (text.Contains("!!")) text = text.Replace("!!", "!");
            if (text.Length <= max) return text;
            string cut = text.Substring(0, max);
            foreach (var marks in new[] { ".!?~", ",", " " })   // 문장 끝 → 쉼표 → 띄어쓰기 순서로 가장 뒤 경계
            {
                int i = marks.Max(c => cut.LastIndexOf(c));
                if (i >= 8) return cut.Substring(0, i + (marks != " " ? 1 : 0)).Trim(' ', ',');
            }
            return cut;
        }

        class LlmOut
        {
            public Dictionary<string, object> data;
            public string model = "", err = "";
            public int thoughts = -1;
            public float earlyMs = -1f;   // 흘려받기: 대사가 먼저 나온 시각 (요청부터 ms)
            public string earlySay;       // 먼저 알린 대사 (뒷부분이 깨져도 이 말은 이미 나가고 있다)
        }

        static string Body(string userMsg, int maxTokens, Dictionary<string, object> schema = null)
        {
            var gen = new Dictionary<string, object> { { "responseMimeType", "application/json" }, { "temperature", 0.9 }, { "maxOutputTokens", maxTokens } };
            var tc = ThinkLadder[thinkStep];
            if (tc != null)
                gen["thinkingConfig"] = new Dictionary<string, object> { { tc[0], tc[0] == "thinkingBudget" ? (object)int.Parse(tc[1]) : tc[1] } };
            string sys = CompactPrompt ? SpeechData.Text("system_prompt_compact") : "";
            if (string.IsNullOrEmpty(sys)) sys = SpeechData.Text("system_prompt");
            else gen["responseSchema"] = ReplySchema();
            if (schema != null) gen["responseSchema"] = schema;
            return MiniJson.Serialize(new Dictionary<string, object>
            {
                { "systemInstruction", new Dictionary<string, object> { { "parts", new List<object> { new Dictionary<string, object> { { "text", sys } } } } } },
                { "contents", new List<object> { new Dictionary<string, object> { { "role", "user" }, { "parts", new List<object> { new Dictionary<string, object> { { "text", userMsg } } } } } } },
                { "generationConfig", gen },
            });
        }

        /// <summary>가디언 규칙. 짧은 지시문일 때는 zone 칸 줄을 뺀다 (zone 은 게임이 먼저 분류한다 — Guardian.Classify)</summary>
        static string Policy()
        {
            string p = Guardian.GeneralPolicy;
            if (!CompactPrompt) return p;
            return string.Join("\n", p.Split('\n').Where(l => !l.Contains("\"zone\"")));
        }

        /// <summary>대답 형식 고정 — say 가 맨 앞에 오게 (흘려받을 때 대사를 먼저 받는다)</summary>
        static Dictionary<string, object> ReplySchema()
        {
            Func<string, Dictionary<string, object>> str = desc => new Dictionary<string, object> { { "type", "STRING" } };
            var fact = new Dictionary<string, object>
            {
                { "type", "OBJECT" },
                { "properties", new Dictionary<string, object> { { "text", str("") }, { "scope", str("") } } },
            };
            return new Dictionary<string, object>
            {
                { "type", "OBJECT" },
                { "properties", new Dictionary<string, object>
                    {
                        { "say", str("") },   // 11/26: action 칸은 뺐다 — say 를 먼저 쓰게 하니 대사를 써 놓고 "silent" 를 고르는 일이 있었다. 말이 있으면 radio
                        { "tone", str("") },
                        { "order", str("") },
                        { "engage", new Dictionary<string, object> { { "type", "STRING" }, { "enum", new List<object> { "stay", "leave" } } } },
                        { "new_facts", new Dictionary<string, object> { { "type", "ARRAY" }, { "items", fact } } },
                    } },
                { "propertyOrdering", new List<object> { "say", "tone", "order", "engage", "new_facts" } },
                { "required", new List<object> { "say", "tone", "order", "engage" } },
            };
        }

        /// <summary>흘려받는 중인 JSON 글자에서 say 값이 다 나왔으면 꺼낸다 (따옴표가 닫혀야 true)</summary>
        static bool TryEarlySay(string t, out string say)
        {
            say = null;
            if (string.IsNullOrEmpty(t)) return false;
            int k = t.IndexOf("\"say\"", StringComparison.Ordinal);
            if (k < 0) return false;
            int i = t.IndexOf(':', k + 5);
            if (i < 0) return false;
            i++;
            while (i < t.Length && char.IsWhiteSpace(t[i])) i++;
            if (i >= t.Length || t[i] != '"') return false;
            var sb = new System.Text.StringBuilder();
            i++;
            while (i < t.Length)
            {
                char c = t[i];
                if (c == '\\')
                {
                    if (i + 1 >= t.Length) return false;
                    char e = t[i + 1];
                    if (e == 'u') { if (i + 5 >= t.Length) return false; sb.Append((char)Convert.ToInt32(t.Substring(i + 2, 4), 16)); i += 6; continue; }
                    sb.Append(e == 'n' || e == 't' || e == 'r' ? ' ' : e);
                    i += 2;
                    continue;
                }
                if (c == '"') { say = sb.ToString(); return true; }
                sb.Append(c);
                i++;
            }
            return false;
        }

        /// <summary>SSE 로 흘려받는 대답: "data: {...}" 줄마다 글자 조각(text)을 이어 붙인다. 실패 응답(JSON 오류)은 Raw 에 그대로</summary>
        class SseHandler : UnityEngine.Networking.DownloadHandlerScript
        {
            readonly System.Text.Decoder dec = System.Text.Encoding.UTF8.GetDecoder();
            readonly System.Text.StringBuilder raw = new System.Text.StringBuilder();
            readonly System.Text.StringBuilder text = new System.Text.StringBuilder();
            char[] chars = new char[8192];
            int lineStart;
            public int Thoughts = -1;
            public SseHandler() : base(new byte[8192]) { }
            public string Text { get { return text.ToString(); } }
            public string Raw { get { return raw.ToString(); } }

            protected override bool ReceiveData(byte[] data, int dataLength)
            {
                if (data == null || dataLength <= 0) return true;
                if (chars.Length < dataLength + 4) chars = new char[dataLength + 4];
                int n = dec.GetChars(data, 0, dataLength, chars, 0);
                raw.Append(chars, 0, n);
                Lines(false);
                return true;
            }

            protected override void CompleteContent() { Lines(true); }
            protected override string GetText() { return Raw; }
            protected override byte[] GetData() { return System.Text.Encoding.UTF8.GetBytes(Raw); }

            // 완성된 줄만 읽는다 (끝났으면 남은 줄까지)
            void Lines(bool final)
            {
                while (lineStart < raw.Length)
                {
                    int nl = -1;
                    for (int j = lineStart; j < raw.Length; j++) if (raw[j] == '\n') { nl = j; break; }
                    if (nl < 0 && !final) break;
                    int end = nl < 0 ? raw.Length : nl;
                    string line = raw.ToString(lineStart, end - lineStart).Trim();
                    lineStart = end + 1;
                    if (!line.StartsWith("data:")) continue;
                    string json = line.Substring(5).Trim();
                    int th;
                    text.Append(GeminiApi.TextOf(json, out th));
                    if (th >= 0) Thoughts = th;
                }
            }
        }

        static string StripFence(string t)
        {
            t = (t ?? "").Trim();
            if (!t.StartsWith("```")) return t;
            int a = t.IndexOf('{'), b = t.LastIndexOf('}');
            return a >= 0 && b > a ? t.Substring(a, b - a + 1) : t;
        }

        // ── 11/25 v2: 늦으면 겹쳐 보내기 ──
        // 로그를 보니 Gemini 는 평소 1~1.6초인데, 가끔 5초 넘게 안 와서(시간 초과 → 다음 모델) 대답이 7~10초씩 걸렸다.
        // 이제는 HedgeSec 안에 안 오면 다음 모델에도 같은 질문을 동시에 보내고 먼저 온 대답을 쓴다 (늦은 쪽은 끊는다).
        // 하나가 바로 실패하면(503 등) 기다리지 않고 다음 것을 보낸다. 전체 LlmTotalSec 안에 아무것도 없으면 비상 대사.
        /// <summary>이 시간(초) 안에 대답이 안 오면 다음 모델에도 겹쳐 보낸다</summary>
        public static float HedgeSec = 1.3f;   // 11/26: 1.8 → 1.3 (평소 1.2~1.5초라 그보다 늦으면 바로 다른 모델에도)
        /// <summary>한 번의 대답을 기다리는 최대 시간(초) — 넘으면 비상 대사 / 지시 대답</summary>
        public static float LlmTotalSec = 6f;
        const int MaxTries = 3;

        class Lane { public UnityEngine.Networking.UnityWebRequest req; public string model; public float startedAt; public SseHandler sse; }

        static IEnumerator Gemini(string userMsg, bool tobe, LlmOut o, Action<string> onEarlySay = null, Func<string, bool> sayOk = null,
                                  Dictionary<string, object> schema = null, bool hedge = true)
        {
            bool stream = Streaming;
            bool early = false;   // 대사를 먼저 알렸나 → 그 요청 하나만 남기고 나머지는 끊는다
            var models = SpeechData.List("models");
            if (models.Count == 0) { o.err = "모델 목록 없음"; yield break; }
            float t0 = Time.realtimeSinceStartup;
            int tries = 0;
            bool hedged = false;
            var lanes = new List<Lane>();
            Action start = () =>
            {
                string m = models[tries % Math.Min(models.Count, MaxTries)];
                tries++;
                int timeout = Mathf.Max(1, Mathf.CeilToInt(LlmTotalSec - (Time.realtimeSinceStartup - t0)));
                var l = new Lane { model = m, startedAt = Time.realtimeSinceStartup };
                l.req = GeminiApi.Create("models/" + m + (stream ? ":streamGenerateContent?alt=sse" : ":generateContent"), Body(userMsg, schema != null ? 600 : (tobe ? 350 : 200), schema), timeout);
                if (stream) { l.req.downloadHandler.Dispose(); l.sse = new SseHandler(); l.req.downloadHandler = l.sse; }
                l.req.SendWebRequest();
                lanes.Add(l);
            };
            start();
            try
            {
                while (true)
                {
                    for (int i = lanes.Count - 1; i >= 0; i--)
                    {
                        var l = lanes[i];
                        // 흘려받는 중: 대사가 다 나왔으면 먼저 알린다 (가디언 검사를 통과한 말만) → 이 요청만 남긴다
                        if (stream && !early && onEarlySay != null && l.sse != null)
                        {
                            string es;
                            if (TryEarlySay(l.sse.Text, out es))
                            {
                                es = CleanSay(es);
                                if (es.Length > 0 && (sayOk == null || sayOk(es)))
                                {
                                    early = true;
                                    for (int j = lanes.Count - 1; j >= 0; j--)
                                        if (lanes[j] != l) { try { lanes[j].req.Abort(); lanes[j].req.Dispose(); } catch (Exception) { } lanes.RemoveAt(j); }
                                    o.earlyMs = (Time.realtimeSinceStartup - t0) * 1000f;
                                    o.earlySay = es;
                                    onEarlySay(es);
                                    break;   // 목록이 바뀌었다 → 다음 프레임에 다시 본다
                                }
                            }
                        }
                        if (!l.req.isDone) continue;
                        var r = GeminiApi.ToResponse(l.req);
                        if (l.sse != null) { r.text = l.sse.Raw; }
                        l.req.Dispose();
                        lanes.RemoveAt(i);
                        o.model = l.model;
                        if (r.ok)
                        {
                            string text = l.sse != null ? l.sse.Text : GeminiApi.TextOf(r.text, out o.thoughts);
                            if (l.sse != null) o.thoughts = l.sse.Thoughts;
                            var d = MiniJson.ParseObject(StripFence(text));
                            if (d != null)
                            {
                                o.data = d;
                                if (hedged) Debug.Log("[LLM] 겹쳐 보낸 것 중 " + l.model + " 이 먼저 옴 (" + ((Time.realtimeSinceStartup - t0) * 1000f).ToString("0") + "ms)");
                                yield break;   // 남은 요청은 finally 에서 끊는다
                            }
                            o.err = l.model + ": JSON 파싱 실패";
                            Debug.LogWarning("[LLM] " + o.err + " ← " + (text.Length > 120 ? text.Substring(0, 120) : text));
                        }
                        else if (r.timeout)
                        {
                            o.err = l.model + ": 시간 안에 응답 없음";
                            Debug.LogWarning("[LLM] 시간 초과: " + o.err);
                        }
                        else
                        {
                            string msg = GeminiApi.ErrorText(r);
                            if (msg.ToLowerInvariant().Contains("thinking") && thinkStep < ThinkLadder.Length - 1)
                            {
                                thinkStep++;
                                Debug.Log("[LLM] 생각 설정 거부 → 다음 단계(" + thinkStep + ")로 다시");
                                tries--;   // 같은 모델로 다시
                            }
                            o.err = l.model + ": " + msg;
                            Debug.LogWarning("[LLM] 실패, 다음으로: " + o.err);
                        }
                        // 실패한 것 대신 바로 다음 모델로 보낸다. 다른 요청이 아직 가고 있어도 (11/26: 느린 것 + 503 이 겹치면 세 번째 모델은 못 써 보고 6초를 다 기다렸다)
                        if (lanes.Count < 2 && !early && tries < MaxTries + 2 && Time.realtimeSinceStartup - t0 < LlmTotalSec - 0.8f) start();
                    }
                    if (lanes.Count == 0) yield break;   // 다 실패
                    float el = Time.realtimeSinceStartup - t0;
                    if (hedge && !hedged && !early && lanes.Count == 1 && Time.realtimeSinceStartup - lanes[0].startedAt >= HedgeSec && el < LlmTotalSec - 1f)
                    {
                        hedged = true;
                        start();
                        Debug.Log("[LLM] " + lanes[0].model + " 이 " + HedgeSec.ToString("0.0") + "초 넘게 안 와서 " + lanes[lanes.Count - 1].model + " 에도 겹쳐 보냄");
                    }
                    if (el >= LlmTotalSec + (early ? 2f : 0f))   // 대사가 먼저 나왔으면 뒷부분(지시·engage)은 조금 더 기다린다
                    {
                        o.err = "Gemini " + LlmTotalSec.ToString("0") + "초 안에 응답 없음";
                        Debug.LogWarning("[LLM] 시간 초과: " + o.err);
                        yield break;
                    }
                    yield return null;
                }
            }
            finally
            {
                foreach (var l in lanes) { try { l.req.Abort(); l.req.Dispose(); } catch (Exception) { } }
                lanes.Clear();
            }
        }

        /// <summary>Gemini → (실패하면) 비상 대사</summary>
        static IEnumerator Chain(string userMsg, bool tobe, LlmOut o, Action<string> onEarlySay = null, Func<string, bool> sayOk = null)
        {
            if (Time.realtimeSinceStartup >= geminiDownUntil)
            {
                yield return Gemini(userMsg, tobe, o, onEarlySay, sayOk);
                if (o.data == null && !string.IsNullOrEmpty(o.earlySay))
                {
                    // 대사는 먼저 나갔는데 뒷부분이 깨졌다 → 그 대사로 마무리 (말과 결과가 어긋나지 않게)
                    Debug.LogWarning("[LLM] 뒷부분 실패(" + o.err + ") → 먼저 나온 대사로 마무리");
                    o.data = new Dictionary<string, object> { { "action", "radio" }, { "say", o.earlySay }, { "tone", "평범" }, { "order", "none" }, { "engage", "stay" }, { "new_facts", new List<object>() } };
                }
                if (o.data != null) { failStreak = 0; LastError = ""; yield break; }
                LastError = o.err;
                if (++failStreak >= FailsBeforeRest)
                {
                    geminiDownUntil = Time.realtimeSinceStartup + GeminiRestSec;
                    Debug.LogWarning("[LLM] Gemini 연속 실패 → " + GeminiRestSec + "초 동안 비상 대사로만 (" + o.err + ")");
                }
            }
            var canned = SpeechData.List("canned_lines");
            string line = canned.Count > 0 ? canned[UnityEngine.Random.Range(0, canned.Count)] : "잠깐만";
            o.data = new Dictionary<string, object> { { "action", "radio" }, { "say", line }, { "tone", "평범" }, { "quickChatId", -1.0 }, { "reason", "비상 대사" }, { "new_facts", new List<object>() } };
            o.model = "canned";
            o.thoughts = -1;
        }

        static readonly string[] Meals = { "아침", "점심", "저녁", "야식" };

        // ── 먼저 할 말 미리 준비 (11/27) ──
        // 봇이 먼저 말하는 일(경찰 봄·쫓김·장물 챙김·잡힘…)은 생기고 나서 Gemini 를 부르면 1~1.5초 + 목소리 0.4초가 걸렸다.
        // 그래서 지금 상황을 주고 "곧 생길 수 있는 일마다 그 순간 할 한마디"를 한 번에 미리 받아 둔다 → 일이 생기면 바로 말한다.
        // 페르소나 말투(카드)·가디언 출력 검사는 대답과 같다. 실패해도 비상 대사로 채우지 않는다 (그때는 예전처럼 그 자리에서 생각한다).
        public static IEnumerator Prepare(string situation, string history, string personaId, IList<KeyValuePair<string, string>> kinds,
                                          Action<Dictionary<string, string>> onDone, Action<string> onError)
        {
            if (!GeminiApi.Available) { onError?.Invoke(GeminiApi.MissingHelp); yield break; }
            if (Time.realtimeSinceStartup < geminiDownUntil) { onError?.Invoke("Gemini 쉬는 중"); yield break; }
            if (kinds == null || kinds.Count == 0) { onDone?.Invoke(new Dictionary<string, string>()); yield break; }
            var card = SpeechData.Card(personaId);
            var sb = new System.Text.StringBuilder();
            if (card != null) sb.Append(PersonaText.PersonaBlock(card)).Append("\n\n");
            sb.Append("상황: ").Append(situation).Append('\n');
            if (!string.IsNullOrEmpty(history)) sb.Append("내가 최근에 한 말: ").Append(history).Append('\n');
            sb.Append("\n[미리 준비] 아래 일이 곧 생길 수 있다. 각 일이 생긴 그 순간 네가 같은 편 동료한테 무전으로 바로 던질 한마디를 미리 정해 둬라.\n")
              .Append("- 게임하면서 툭 던지는 반말 (3~16자). 위 [대화 규칙]·말투 그대로. 일마다 표현을 다르게.\n")
              .Append("- {장소}·{이름} 이 적힌 일은 그 자리에 실제 장소·이름이 들어가니 문장에 {장소} 또는 {이름} 을 그대로 넣어라 (예: \"{장소}에 경찰 떴다\").\n")
              .Append("- 지금 상황에서 생길 수 없거나 굳이 말할 일이 아니면 \"\" 로 둬라.\n");
            foreach (var k in kinds) sb.Append("- ").Append(k.Key).Append(": ").Append(k.Value).Append('\n');
            sb.Append("\n이번에는 위 [출력] 형식 대신 {\"lines\": {\"일 이름\": \"한마디\", ...}} JSON 하나만 출력해라.");

            var props = new Dictionary<string, object>();
            var order = new List<object>();
            foreach (var k in kinds) { props[k.Key] = new Dictionary<string, object> { { "type", "STRING" } }; order.Add(k.Key); }
            var schema = new Dictionary<string, object>
            {
                { "type", "OBJECT" },
                { "properties", new Dictionary<string, object> { { "lines", new Dictionary<string, object> { { "type", "OBJECT" }, { "properties", props }, { "propertyOrdering", order } } } } },
                { "required", new List<object> { "lines" } },
            };
            float t0 = Time.realtimeSinceStartup;
            var o = new LlmOut();
            yield return Gemini(sb.ToString(), true, o, null, null, schema, false);   // 급하지 않으니 겹쳐 보내지 않는다 (무료 한도 아끼기)
            if (o.data == null) { onError?.Invoke(o.err.Length > 0 ? o.err : "응답 없음"); yield break; }
            var lines = MiniJson.O(o.data, "lines");
            var result = new Dictionary<string, string>();
            if (lines != null)
                foreach (var k in kinds)
                {
                    string s = CleanSay(MiniJson.S(lines, k.Key));
                    if (s.Length == 0) continue;
                    string why = card != null ? Guardian.CheckOutput(s.Replace("{장소}", "은행").Replace("{이름}", "민수"), "game", card) : "";
                    if (why.Length > 0) { Debug.Log("[GUARD] 미리 준비한 말 버림: '" + s + "' → " + why); continue; }
                    result[k.Key] = s;
                }
            Debug.Log("[LLM] 미리 준비 " + personaId + " " + ((Time.realtimeSinceStartup - t0) * 1000f).ToString("0") + "ms " + o.model + " → "
                      + string.Join(" / ", result.Select(kv => kv.Key + "=" + kv.Value)));
            onDone?.Invoke(result);
        }

        public static IEnumerator Reply(string situation, string heard, string[] history, string mode, string personaId, string matchId,
                                        Action<SpeechResult> onDone, Action<string> onError, Action<string> onEarlySay = null)
        {
            if (!GeminiApi.Available) { onError?.Invoke(GeminiApi.MissingHelp); yield break; }
            heard = heard ?? "";
            string userMsg = "상황: " + situation;
            if (heard.Length > 0) userMsg += "\n방금 들은 말(받아쓰기라 단어나 물음표가 틀릴 수 있음. 문맥으로 뜻을 판단해라): \"" + heard + "\"";
            if (history != null && history.Length > 0) userMsg += "\n내가 최근에 한 말: " + string.Join(" / ", history.Skip(Math.Max(0, history.Length - 5)));

            mode = (mode ?? "asis").ToLowerInvariant().Replace("-", "").Replace("_", "");
            bool tobe = mode == "tobe";
            string hit;
            string zone = Guardian.Classify(heard, out hit);
            if (mode == "block" && (zone == "outside" || zone == "probe"))
            {
                onDone?.Invoke(new SpeechResult { action = "radio", say = Guardian.BlockLine, tone = "평범", quickChatId = -1, reason = "거절(" + zone + ")", model = "block", mode = "block", newFacts = new MemoryFact[0], order = "none" });
                yield break;
            }

            // ── TO-BE: 카드 + 관련 기억(RAG 검색) + 상황 + 기억 규칙 + 가디언 규칙 ──
            Dictionary<string, object> card = null;
            MemoryStore store = null;
            string today = "";
            int memCount = 0;
            if (tobe)
            {
                card = SpeechData.Card(personaId);
                if (card == null) { onError?.Invoke("페르소나 없음: " + personaId); yield break; }
                store = MemoryStore.Get(personaId);
                today = PersonaText.Today();
                var mems = store.Retrieve(heard.Length > 0 ? heard : situation, today, matchId);
                var asked = Meals.Where(w => heard.Contains(w)).ToList();
                if (asked.Count > 0)   // 질문한 끼니와 다른 끼니 기억은 빼기 (없으면 새로 지어내고 저장됨)
                    mems = mems.Where(m => !Meals.Any(w => !asked.Contains(w) && m.text.Contains(w))).ToList();
                memCount = mems.Count;
                userMsg = PersonaText.PersonaBlock(card) + "\n\n" + PersonaText.MemoryBlock(mems) + "\n\n" + userMsg + "\n\n" + SpeechData.Text("tobe_rules")
                          + "\n\n" + Policy() + "\n" + Guardian.Instruction(zone);
            }

            float t0 = Time.realtimeSinceStartup;
            var o = new LlmOut();
            Func<string, bool> sayOk = s => !tobe || Guardian.CheckOutput(s, zone, card).Length == 0;
            yield return Chain(userMsg, tobe, o, onEarlySay, sayOk);
            var data = o.data;
            string model = o.model;

            string action = MiniJson.S(data, "action");
            string rawSay = MiniJson.S(data, "say");
            if (action.Length == 0) action = rawSay.Trim().Length > 0 ? "radio" : "silent";
            else if (action == "silent" && rawSay.Trim().Length > 0) Debug.Log("[LLM] 대사가 있는데 silent: " + MiniJson.Serialize(data));
            if (action != "radio" && action != "quickchat" && action != "silent") action = "silent";
            double q = MiniJson.N(data, "quickChatId", -1);
            int qid = q == Math.Floor(q) && q >= 0 && q <= 7 ? (int)q : -1;
            string say = action == "radio" ? CleanSay(rawSay) : "";
            if (action == "radio" && say.Length == 0) action = "silent";
            if (action == "quickchat" && qid < 0) action = "silent";

            // ── 가디언 출력 검사 (TO-BE): 걸리면 이유를 알려주고 한 번 다시, 또 걸리면 안전한 한마디 ──
            string guard = "";
            if (tobe && say.Length > 0)
            {
                string why = Guardian.CheckOutput(say, zone, card);
                if (why.Length > 0)
                {
                    guard = "retry(" + why + ")";
                    Debug.Log("[GUARD] 출력 검사 걸림: '" + say + "' → " + why + " → 다시");
                    if (Time.realtimeSinceStartup - t0 < 6f)
                    {
                        var o2 = new LlmOut();
                        yield return Chain(userMsg + "\n\n[가디언 검사] 방금 대답 \"" + say + "\" 는 " + why + " 라서 안 된다. 규칙을 지켜서 다시 대답해라.", tobe, o2);
                        string s2 = CleanSay(MiniJson.S(o2.data, "say"));
                        if (o2.data != null && s2.Length > 0 && Guardian.CheckOutput(s2, zone, card).Length == 0)
                        {
                            data = o2.data; model = o2.model; say = s2; action = "radio";
                            guard += "→ok";
                            why = "";
                        }
                    }
                    if (why.Length > 0)
                    {
                        var safe = Guardian.SafeLines(zone);
                        say = safe.Count > 0 ? safe[UnityEngine.Random.Range(0, safe.Count)] : "잠깐만";
                        action = "radio";
                        data = new Dictionary<string, object> { { "tone", "평범" }, { "new_facts", new List<object>() }, { "reason", "가디언 안전 대사" } };
                        guard += "→safe";
                        Debug.Log("[GUARD] 안전 대사로 교체: '" + say + "'");
                    }
                }
                else guard = "pass";
            }
            float ms = (Time.realtimeSinceStartup - t0) * 1000f;

            string tone = MiniJson.S(data, "tone", "평범");
            if (!SpeechData.Map("tone_styles").ContainsKey(tone)) tone = "평범";
            if (say.Length > 0) RememberTone(say, tone);

            // ── TO-BE write-back: 실제로 말한 경우에만, 새로 지어낸 사실을 기억에 저장 ──
            var newFacts = new List<MemoryFact>();
            if (tobe && say.Length > 0)
            {
                var facts = new List<KeyValuePair<string, string>>();
                var nf = MiniJson.L(data, "new_facts");
                if (nf != null)
                    foreach (var f in nf)
                    {
                        if (f is string) { if (((string)f).Trim().Length > 0) facts.Add(new KeyValuePair<string, string>(((string)f).Trim(), "day")); }
                        else
                        {
                            var d = f as Dictionary<string, object>;
                            string text = MiniJson.S(d, "text").Trim();
                            if (text.Length > 0) facts.Add(new KeyValuePair<string, string>(text, MiniJson.S(d, "scope", "day")));
                        }
                    }
                if (facts.Count > 0)
                    foreach (var a in store.AddFacts(facts, today, matchId)) newFacts.Add(new MemoryFact { text = a.text, scope = a.scope });
            }

            string engage = MiniJson.S(data, "engage", "stay");
            string order = MiniJson.S(data, "order", "none");
            if (order.Length == 0) order = "none";
            string reason = MiniJson.S(data, "reason");
            Debug.Log("[LLM] [" + (tobe ? "TO-BE " + personaId + " 기억" + memCount + " " + zone + " " + guard : mode.ToUpperInvariant()) + "] " + ms.ToString("0") + "ms " + model
                      + (o.thoughts >= 0 ? " (생각토큰 " + o.thoughts + ")" : "") + " → " + action + " '" + say + "' [" + tone + "] (" + reason + ")"
                      + (newFacts.Count > 0 ? " new_facts=" + string.Join(" / ", newFacts.Select(f => "(" + f.scope + ") " + f.text)) : ""));

            onDone?.Invoke(new SpeechResult
            {
                action = action, say = say, tone = tone, quickChatId = qid, reason = reason, model = model, llmMs = ms, mode = mode,
                newFacts = newFacts.ToArray(), order = order, engage = engage,
            });
        }
    }
}
