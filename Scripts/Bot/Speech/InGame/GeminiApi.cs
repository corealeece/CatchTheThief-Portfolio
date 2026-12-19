using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEngine;
using UnityEngine.Networking;

namespace CTT.Bot.Speech
{
    /// <summary>
    /// 게임이 Gemini 를 직접 부른다 (파이썬 서버 없이).
    ///
    /// 키를 찾는 순서 — 먼저 찾은 것을 쓴다:
    ///   1) 게임 설정에 넣은 키 (PlayerPrefs, SetUserKey)
    ///   2) gemini_key.txt  — 게임 실행 파일 옆(에디터는 프로젝트 폴더) / 저장 폴더(persistentDataPath) / StreamingAssets/SpeechAI
    ///   3) 환경 변수 GEMINI_API_KEY, GOOGLE_API_KEY
    /// gemini_proxy.txt (또는 환경 변수 CTT_GEMINI_PROXY)에 주소가 있으면 구글 대신 그 주소로 보낸다
    ///   → 키를 게임에 넣지 않고 중계 서버에만 두는 방식으로 바꿀 때 쓴다. 코드는 그대로.
    /// 키 값은 어디에도 출력하지 않는다.
    /// </summary>
    public static class GeminiApi
    {
        public const string DefaultBase = "https://generativelanguage.googleapis.com/v1beta";
        const string PrefKey = "ctt.gemini.key";
        static bool looked;
        static string key = "", source = "없음", baseUrl = DefaultBase;

        public class Response
        {
            public bool ok, timeout;
            public long status;
            public string text = "", error = "";
        }

        public static void Refresh() { looked = false; }

        /// <summary>Gemini 를 부를 수 있나 (키가 있거나 중계 주소가 있음)</summary>
        public static bool Available { get { Look(); return key.Length > 0 || baseUrl != DefaultBase; } }
        /// <summary>키를 어디서 찾았는지 (화면 표시용. 키 값은 아님)</summary>
        public static string Source { get { Look(); return source; } }
        public const string MissingHelp = "Gemini 키 없음 — 실행 파일 옆에 gemini_key.txt 를 두거나 환경 변수 GEMINI_API_KEY 를 설정";

        public static void SetUserKey(string k)
        {
            PlayerPrefs.SetString(PrefKey, (k ?? "").Trim());
            PlayerPrefs.Save();
            Refresh();
        }

        static IEnumerable<string> Places(string name)
        {
            string root = null;
            try { root = Directory.GetParent(Application.dataPath).FullName; } catch (Exception) { }
            if (root != null) yield return Path.Combine(root, name);
            yield return Path.Combine(Application.persistentDataPath, name);
            yield return Path.Combine(Application.streamingAssetsPath, "SpeechAI", name);
        }

        static string ReadFirstLine(string name, out string where)
        {
            foreach (var p in Places(name))
            {
                try
                {
                    if (!File.Exists(p)) continue;
                    foreach (var line in File.ReadAllLines(p))
                    {
                        string t = line.Trim();
                        if (t.Length > 0 && !t.StartsWith("#")) { where = p; return t; }
                    }
                }
                catch (Exception) { }
            }
            where = null;
            return null;
        }

        static void Look()
        {
            if (looked) return;
            looked = true;
            key = ""; source = "없음"; baseUrl = DefaultBase;
            string where;
            string proxy = ReadFirstLine("gemini_proxy.txt", out where) ?? Environment.GetEnvironmentVariable("CTT_GEMINI_PROXY");
            if (!string.IsNullOrEmpty(proxy)) { baseUrl = proxy.Trim().TrimEnd('/'); source = "중계 서버"; }

            string k = PlayerPrefs.GetString(PrefKey, "");
            if (k.Length > 0) { key = k; if (baseUrl == DefaultBase) source = "게임 설정"; return; }
            k = ReadFirstLine("gemini_key.txt", out where);
            if (!string.IsNullOrEmpty(k)) { key = k; if (baseUrl == DefaultBase) source = "gemini_key.txt (" + Path.GetFileName(Path.GetDirectoryName(where)) + ")"; return; }
            foreach (var name in new[] { "GEMINI_API_KEY", "GOOGLE_API_KEY" })
            {
                k = Environment.GetEnvironmentVariable(name);
                if (string.IsNullOrEmpty(k)) k = Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.User);   // 게임을 켠 뒤에 등록한 경우
                if (!string.IsNullOrEmpty(k)) { key = k.Trim(); if (baseUrl == DefaultBase) source = "환경 변수 " + name; return; }
            }
        }

        /// <summary>path 예: "models/gemini-3.5-flash-lite:generateContent"</summary>
        public static IEnumerator Post(string path, string body, int timeoutSec, Action<Response> done)
        {
            using (var req = Create(path, body, timeoutSec))
            {
                yield return req.SendWebRequest();
                done(ToResponse(req));
            }
        }

        /// <summary>보내기 전 요청 (직접 SendWebRequest·Dispose 한다). 여러 개를 동시에 보낼 때 (InGameDialogue 겹쳐 보내기)</summary>
        public static UnityWebRequest Create(string path, string body, int timeoutSec)
        {
            Look();
            var req = new UnityWebRequest(baseUrl + "/" + path, "POST");
            req.uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(body));
            req.downloadHandler = new DownloadHandlerBuffer();
            req.SetRequestHeader("Content-Type", "application/json");
            if (key.Length > 0) req.SetRequestHeader("x-goog-api-key", key);
            req.timeout = Mathf.Max(1, timeoutSec);
            return req;
        }

        /// <summary>끝난 요청 → 결과</summary>
        public static Response ToResponse(UnityWebRequest req)
        {
            var r = new Response
            {
                ok = req.result == UnityWebRequest.Result.Success,
                status = req.responseCode,
                text = req.downloadHandler != null ? req.downloadHandler.text ?? "" : "",
                error = req.error ?? "",
            };
            r.timeout = !r.ok && r.error.ToLowerInvariant().Contains("timeout");
            return r;
        }

        /// <summary>실패 응답 → 사람이 읽을 한 줄 ("429 RESOURCE_EXHAUSTED: …")</summary>
        public static string ErrorText(Response r)
        {
            var root = MiniJson.ParseObject(r.text);
            var e = MiniJson.O(root, "error");
            string msg = e != null ? MiniJson.S(e, "status") + ": " + MiniJson.S(e, "message") : r.error;
            if (msg.Length > 300) msg = msg.Substring(0, 300);
            return (r.status > 0 ? r.status + " " : "") + msg;
        }

        /// <summary>generateContent 응답에서 글자만 꺼낸다 (생각 부분은 뺀다). thoughts = 생각에 쓴 토큰 수(없으면 -1)</summary>
        public static string TextOf(string responseJson, out int thoughts)
        {
            thoughts = -1;
            var root = MiniJson.ParseObject(responseJson);
            var usage = MiniJson.O(root, "usageMetadata");
            if (usage != null && usage.ContainsKey("thoughtsTokenCount")) thoughts = (int)MiniJson.N(usage, "thoughtsTokenCount");
            var cands = MiniJson.L(root, "candidates");
            if (cands == null || cands.Count == 0) return "";
            var parts = MiniJson.L(MiniJson.O(cands[0] as Dictionary<string, object>, "content"), "parts");
            if (parts == null) return "";
            var sb = new StringBuilder();
            foreach (var p in parts)
            {
                var d = p as Dictionary<string, object>;
                if (d == null) continue;
                object th;
                if (d.TryGetValue("thought", out th) && th is bool && (bool)th) continue;
                sb.Append(MiniJson.S(d, "text"));
            }
            return sb.ToString();
        }
    }
}
