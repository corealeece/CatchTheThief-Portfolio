using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using UnityEngine;

namespace CTT.Bot.Speech
{
    /// <summary>
    /// 들은 소리(16kHz) → 글자, 게임 안에서 (파이썬 서버 /asr 를 옮긴 것).
    ///   앞처리: 보내지 않은 무음 잘라내기, 작은 소리 키우기, 너무 작으면(숨소리·잡음) 건너뛰기
    ///   인식  : 로컬 Whisper(모델 파일이 있으면) → 없으면 Gemini 에 소리를 보내 받아쓰기
    ///   뒤처리: 같은 말 반복·유튜브 자막 같은 환각 버리기
    /// </summary>
    public static class InGameAsr
    {
        static readonly Regex Repeat = new Regex(@"(.{2,12}?)(?:[ ,.]*\1){3,}");   // 같은 말 4번 이상 반복 = 환각
        /// <summary>
        /// 로컬 Whisper 가 없거나 실패했을 때 Gemini 에 소리를 보내 받아쓸지. 기본은 끔 —
        /// 켜면 마이크에 잡힌 소리가 구글로 가고(무료 구간은 구글이 제품 개선에 쓸 수 있음) 한도도 쓴다. VoiceConfig.speechCloudAsr
        /// </summary>
        public static bool AllowCloud = false;
        static bool CloudOk { get { return AllowCloud && GeminiApi.Available; } }
        public static string Describe
        {
            get
            {
                if (LocalWhisper.Ready && !(LocalWhisper.Slow && CloudOk)) return LocalWhisper.Describe;
                return CloudOk ? "Gemini 받아쓰기 (인터넷)" : "불가 — " + LocalWhisper.Status;
            }
        }

        public static IEnumerator Warmup(Action<string> report)
        {
            yield return SafeCoroutine.Run(LocalWhisper.Warmup(report), e => Debug.LogWarning("[ASR] 로컬 Whisper 준비 실패: " + e.Message));
        }

        public static IEnumerator Transcribe(float[] pcm16k, Action<AsrResult> onDone, Action<string> onError)
        {
            float t0 = Time.realtimeSinceStartup;
            // 앞뒤로 보내지 않은 무음(값이 0인 구간) 제거 — 0.1초 여유
            int first = -1, last = -1;
            for (int i = 0; i < pcm16k.Length; i++)
                if (Mathf.Abs(pcm16k[i]) > 1e-4f) { if (first < 0) first = i; last = i; }
            float[] audio = pcm16k;
            if (first >= 0)
            {
                int a = Mathf.Max(0, first - 1600), b = Mathf.Min(pcm16k.Length, last + 1600);
                audio = new float[b - a];
                Array.Copy(pcm16k, a, audio, 0, audio.Length);
            }
            float peak = 0f;
            for (int i = 0; i < audio.Length; i++) peak = Mathf.Max(peak, Mathf.Abs(audio[i]));
            float seconds = audio.Length / 16000f;
            if (peak > 0f && peak < 0.5f)   // 소리가 작으면 키운다 (마이크 입력이 작아도 인식되게)
            {
                float g = 0.9f / peak;
                var louder = new float[audio.Length];
                for (int i = 0; i < audio.Length; i++) louder[i] = audio[i] * g;
                audio = louder;
            }

            string text = "", device = "skip", err = null;
            if (peak >= 0.03f)   // 원래 소리가 아주 작음 = 숨소리·잡음 (키워도 말이 아님)
            {
                // 로컬이 준비됐으면 로컬. 단, 이 PC 에서 로컬이 너무 느리고(그래픽 가속 안 됨) 인터넷 받아쓰기가 허용돼 있으면 그쪽으로
                bool useLocal = LocalWhisper.Ready && !(LocalWhisper.Slow && CloudOk);
                if (useLocal)
                {
                    device = LocalWhisper.Describe;
                    yield return SafeCoroutine.Run(LocalWhisper.Transcribe(audio, t => text = t, e => err = e), e => err = e.Message);
                }
                if (!useLocal || err != null)
                {
                    if (!CloudOk) { onError(err ?? "음성 인식 불가 — 로컬 Whisper 없음: " + LocalWhisper.Status); yield break; }
                    err = null;
                    device = "gemini";
                    yield return SafeCoroutine.Run(GeminiTranscribe(audio, t => text = t, e => err = e), e => err = e.Message);
                    if (err != null) { onError(err); yield break; }
                }
            }
            text = (text ?? "").Trim();
            if (Repeat.IsMatch(text)) text = "";
            if (SpeechData.List("hallucinations").Any(h => text.Contains(h))) text = "";
            float ms = (Time.realtimeSinceStartup - t0) * 1000f;
            Debug.Log("[ASR] " + ms.ToString("0") + "ms (" + device + ") " + seconds.ToString("0.0") + "s 원래음량 " + peak.ToString("0.00") + " → '" + text + "'");
            onDone(new AsrResult { text = text, asrMs = ms, seconds = seconds, device = device });
        }

        // ── Gemini 받아쓰기 (로컬 모델이 없을 때) ──
        static IEnumerator GeminiTranscribe(float[] audio, Action<string> onText, Action<string> onError)
        {
            string prompt = "이 소리는 한국어로 하는 게임 음성 채팅이다. 들리는 말만 그대로 받아써라. 설명하지 마라. "
                            + "말이 없거나 알아들을 수 없으면 text 를 빈 문자열로 해라. "
                            + "자주 나오는 말: " + SpeechData.Text("asr_hint") + "\n출력은 JSON 하나: {\"text\": \"받아쓴 말\"}";
            var body = MiniJson.Serialize(new Dictionary<string, object>
            {
                { "contents", new List<object> { new Dictionary<string, object> { { "role", "user" }, { "parts", new List<object>
                    {
                        new Dictionary<string, object> { { "inlineData", new Dictionary<string, object> { { "mimeType", "audio/wav" }, { "data", Convert.ToBase64String(Wav16(audio, 16000)) } } } },
                        new Dictionary<string, object> { { "text", prompt } },
                    } } } } },
                { "generationConfig", new Dictionary<string, object> { { "responseMimeType", "application/json" }, { "temperature", 0.0 }, { "maxOutputTokens", 120 } } },
            });
            string lastErr = "";
            foreach (var model in SpeechData.List("models").Take(2))
            {
                GeminiApi.Response r = null;
                yield return GeminiApi.Post("models/" + model + ":generateContent", body, 10, x => r = x);
                if (r.ok)
                {
                    int thoughts;
                    var d = MiniJson.ParseObject(GeminiApi.TextOf(r.text, out thoughts));
                    onText(MiniJson.S(d, "text"));
                    yield break;
                }
                lastErr = model + ": " + (r.timeout ? "응답 없음" : GeminiApi.ErrorText(r));
                if (r.timeout) break;
            }
            onError("Gemini 받아쓰기 실패 — " + lastErr);
        }

        /// <summary>-1~1 소리 → 16비트 wav 파일 모양의 바이트</summary>
        public static byte[] Wav16(float[] pcm, int sampleRate)
        {
            int n = pcm.Length * 2;
            var b = new byte[44 + n];
            Action<int, string> tag = (at, s) => { for (int i = 0; i < 4; i++) b[at + i] = (byte)s[i]; };
            Action<int, int> i32 = (at, v) => { b[at] = (byte)v; b[at + 1] = (byte)(v >> 8); b[at + 2] = (byte)(v >> 16); b[at + 3] = (byte)(v >> 24); };
            Action<int, int> i16 = (at, v) => { b[at] = (byte)v; b[at + 1] = (byte)(v >> 8); };
            tag(0, "RIFF"); i32(4, 36 + n); tag(8, "WAVE"); tag(12, "fmt "); i32(16, 16); i16(20, 1); i16(22, 1);
            i32(24, sampleRate); i32(28, sampleRate * 2); i16(32, 2); i16(34, 16); tag(36, "data"); i32(40, n);
            for (int i = 0; i < pcm.Length; i++)
            {
                int v = Mathf.Clamp(Mathf.RoundToInt(pcm[i] * 32767f), -32768, 32767);
                b[44 + i * 2] = (byte)v; b[45 + i * 2] = (byte)(v >> 8);
            }
            return b;
        }
    }

    /// <summary>
    /// 로컬 Whisper (whisper.unity 패키지가 설치되고 모델 파일이 있을 때만 켜진다).
    /// 패키지가 없으면 이 클래스는 "준비 안 됨"으로만 남고, 받아쓰기는 Gemini 로 넘어간다.
    /// </summary>
    public static partial class LocalWhisper
    {
        public static bool Ready { get; private set; }
        public static string Describe { get; private set; } = "로컬 Whisper 없음";
        public static string Status { get; private set; } = "";

        public static IEnumerator Warmup(Action<string> report)
        {
#if CTT_WHISPER
            yield return WarmupImpl(report);
#else
            Status = "whisper.unity 패키지 없음";
            yield break;
#endif
        }

        public static IEnumerator Transcribe(float[] audio16k, Action<string> onText, Action<string> onError)
        {
#if CTT_WHISPER
            yield return TranscribeImpl(audio16k, onText, onError);
#else
            onError("로컬 Whisper 없음");
            yield break;
#endif
        }
    }
}
