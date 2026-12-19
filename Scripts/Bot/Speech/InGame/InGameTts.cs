using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;

namespace CTT.Bot.Speech
{
    /// <summary>코루틴 안에서 난 예외를 잡아 주는 도우미 — 안쪽 코루틴이 터져도 바깥(봇)이 멈추지 않게 오류로 바꿔 돌려준다</summary>
    public static class SafeCoroutine
    {
        public static IEnumerator Run(IEnumerator inner, Action<Exception> onException)
        {
            var stack = new Stack<IEnumerator>();
            stack.Push(inner);
            while (stack.Count > 0)
            {
                var top = stack.Peek();
                bool moved;
                object cur = null;
                try { moved = top.MoveNext(); if (moved) cur = top.Current; }
                catch (Exception e)
                {
                    while (stack.Count > 0) { var d = stack.Pop() as IDisposable; try { if (d != null) d.Dispose(); } catch (Exception) { } }
                    onException(e);
                    yield break;
                }
                if (!moved) { stack.Pop(); var d = top as IDisposable; if (d != null) d.Dispose(); continue; }
                if (cur is IEnumerator) stack.Push((IEnumerator)cur);
                else yield return cur;
            }
        }
    }

    /// <summary>
    /// 대사 → 목소리, 게임 안에서 (파이썬 서버 /tts 를 옮긴 것).
    /// 로컬 Supertonic → 앞뒤 무음 제거 → 사람 마이크와 비슷하게(소리 크기 절반, 말 시작 전 짧은 침묵).
    /// </summary>
    public static class InGameTts
    {
        /// <summary>다듬는 횟수. 낮을수록 빠르고 높을수록 깔끔 (파이썬 서버 기본 8)</summary>
        public static int Steps = 5;   // 11/27: 8 → 5 (봇 대답 빠르게 — 실측 470ms → 300ms. 가면 변조를 한 번 더 거쳐서 차이가 잘 안 들린다)
        /// <summary>(예전) 로컬 TTS 가 사람 마이크보다 2배쯤 크다고 보고 절반으로 줄였다. 11/25: 가면 변조·무전 필터를 거치면 사람보다 훨씬 작아서
        /// (보낸 소리 평균 RMS 0.025 — 사람은 0.1 안팎) 안 들린다는 말이 나왔다 → 이제는 말소리 크기를 TargetRms 로 맞추고, 이 값은 그 뒤에 곱하는 미세 조정</summary>
        public static float LocalGain = 1f;
        /// <summary>봇 말소리(유성 구간) 목표 RMS. 사람 마이크로 말하는 크기쯤 (0.12 ≈ -18 dBFS). 봉우리는 0.8 넘으면 부드럽게 누른다</summary>
        public static float TargetRms = 0.13f;
        /// <summary>사람은 버튼을 누르고 0.3초쯤 뒤에 말을 시작한다 → 앞에 짧은 침묵 (최소, 최대 ms).
        /// 11/26: 200~450 → 40~120 — 대답이 늦다는 말이 많아서 일부러 넣던 기다림을 거의 없앴다 (평균 0.25초 빨라짐)</summary>
        public static Vector2Int LeadMs = new Vector2Int(40, 120);

        static SupertonicTts local;
        static bool loading, loaded, busy;
        /// <summary>
        /// 11/28: 미리 만드는 소리(background)는 이 PC 사람이 말하는 동안 미룬다 — 합성이 CPU 를 다 쓰는 0.4~0.6초 동안
        /// 내 목소리 변환(Beatrice)이 블록 20ms 에 29ms 로 느려져 밀렸다 (실측 12ms → 29ms). 최대 HoldMaxSec 까지만 미룬다
        /// </summary>
        public static float HoldMaxSec = 10f;
        static bool LocalSpeaking()
        {
            var m = CatchTheThief.Game.Application.MatchManager.Instance;
            var v = m != null ? m.Voice as CatchTheThief.Voice.Facade.VoiceSystem : null;
            return v != null && v.LocalSpeaking;
        }
        static int urgentWaiting;   // 지금 말할 소리를 기다리는 수
        static string loadErr = "";
        public static float LastMs { get; private set; }

        public static string Describe
        {
            get { return loaded ? "Supertonic (게임 내, " + Steps + "단계)" : loadErr.Length > 0 ? "불가 — " + loadErr : "준비 전"; }
        }

        public static IEnumerator Warmup(Action<string> report)
        {
            if (loaded || loadErr.Length > 0) yield break;
            if (loading) { while (loading) yield return null; yield break; }
            loading = true;
            float t0 = Time.realtimeSinceStartup;
            var tts = new SupertonicTts();
            string err = "";
            yield return SafeCoroutine.Run(tts.Load(e => err = e, report), e => err = e.Message);
            if (err.Length == 0)
            {
                // 첫 합성은 느리다(모델 안쪽 준비) → 미리 한 번 돌려 둔다
                if (report != null) report("말하기 모델 데우는 중…");
                yield return SafeCoroutine.Run(tts.Run("어", "M1", 1.05f, 2, w => { }, e => err = e), e => err = e.Message);
            }
            if (err.Length == 0) { local = tts; loaded = true; Debug.Log("[TTS] Supertonic 준비됨 (" + (Time.realtimeSinceStartup - t0).ToString("0.0") + "초)"); }
            else { loadErr = err; tts.Dispose(); Debug.LogWarning("[TTS] 게임 내 TTS 사용 불가: " + err); }
            loading = false;
        }

        /// <summary>실패한 뒤 다시 시도할 수 있게 (모델 파일을 넣은 뒤 등)</summary>
        public static void Reset()
        {
            if (local != null) local.Dispose();
            local = null; loaded = false; loading = false; busy = false; loadErr = "";
        }

        /// <param name="background">11/27: 미리 만들어 두는 소리(지시 대답·미리 준비한 말). 지금 말할 소리(대답)가 기다리고 있으면 양보한다 —
        /// 판 시작 때 봇 넷이 미리 합성을 몰아서 하는 동안 대답 목소리가 30초 가까이 밀렸다</param>
        public static IEnumerator Synthesize(string text, string personaId, string voiceOverride, Action<float[], int, float> onDone, Action<string> onError, bool background = false)
        {
            float t0 = Time.realtimeSinceStartup;
            yield return Warmup(null);
            if (!loaded) { onError("게임 내 TTS 사용 불가: " + loadErr); yield break; }

            var v = MiniJson.O(SpeechData.Card(personaId), "voice");
            string voice = MiniJson.S(v, "local", "M1");
            float speed = (float)MiniJson.N(v, "local_speed", 1.05);
            if (!string.IsNullOrEmpty(voiceOverride)) voice = voiceOverride;

            // 짧은 말("어...", "음..." 같은 필러)은 한 번 만든 소리를 파일로 다시 쓴다 → 두 번째 판부터는 바로 나온다
            string cache = text.Trim().Length <= CacheMaxChars ? CachePath(voice, speed, text) : null;
            float[] trimmed = cache != null ? ReadCache(cache) : null;
            float rawSec = 0f;
            if (trimmed == null)
            {
                // 모델은 하나 → 한 번에 한 문장. 지금 말할 소리가 먼저 (미리 만드는 소리는 기다리는 대답이 없을 때만)
                if (background)
                {
                    float holdUntil = Time.realtimeSinceStartup + HoldMaxSec;
                    while (busy || urgentWaiting > 0 || (LocalSpeaking() && Time.realtimeSinceStartup < holdUntil)) yield return null;
                }
                else { urgentWaiting++; try { while (busy) yield return null; } finally { urgentWaiting--; } }
                busy = true;
                float[] wav = null;
                string err = null;
                try
                {
                    yield return SafeCoroutine.Run(local.Run(GameLexicon.Speakable(text), voice, speed, Steps, w => wav = w, e => err = e), e => err = e.Message);
                }
                finally { busy = false; }
                if (wav == null) { onError("TTS 실패: " + (err ?? "결과 없음")); yield break; }
                rawSec = wav.Length / (float)SupertonicTts.SampleRate;
                trimmed = TrimSilence(wav, SupertonicTts.SampleRate);
                if (cache != null) WriteCache(cache, trimmed);
            }

            var pcm = HumanParity(trimmed, SupertonicTts.SampleRate);
            LastMs = (Time.realtimeSinceStartup - t0) * 1000f;
            Debug.Log("[TTS] Supertonic (" + voice + ") " + LastMs.ToString("0") + "ms  " + (rawSec > 0f ? rawSec.ToString("0.00") + "s → 무음 제거 " : "저장해 둔 소리 ")
                      + (trimmed.Length / (float)SupertonicTts.SampleRate).ToString("0.00") + "s  '" + text + "'");
            onDone(pcm, SupertonicTts.SampleRate, LastMs);
        }

        // ── 짧은 말 저장 (PC 마다, persistentDataPath/SpeechAI/tts_cache) ──
        const int CacheMaxChars = 10;
        static string CacheDir { get { return System.IO.Path.Combine(Application.persistentDataPath, "SpeechAI", "tts_cache"); } }

        static string CachePath(string voice, float speed, string text)
        {
            string key = voice + "|" + speed.ToString("0.00") + "|" + Steps + "|" + text.Trim();
            using (var sha = System.Security.Cryptography.SHA1.Create())
                return System.IO.Path.Combine(CacheDir, BitConverter.ToString(sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(key))).Replace("-", "").Substring(0, 20) + ".pcm");
        }

        static float[] ReadCache(string path)
        {
            try
            {
                if (!System.IO.File.Exists(path)) return null;
                var b = System.IO.File.ReadAllBytes(path);
                var o = new float[b.Length / 2];
                for (int i = 0; i < o.Length; i++) o[i] = (short)(b[i * 2] | (b[i * 2 + 1] << 8)) / 32768f;
                return o.Length > 0 ? o : null;
            }
            catch (Exception) { return null; }
        }

        static void WriteCache(string path, float[] pcm)
        {
            try
            {
                System.IO.Directory.CreateDirectory(CacheDir);
                var b = new byte[pcm.Length * 2];
                for (int i = 0; i < pcm.Length; i++)
                {
                    int v = Mathf.Clamp(Mathf.RoundToInt(pcm[i] * 32767f), -32768, 32767);
                    b[i * 2] = (byte)v; b[i * 2 + 1] = (byte)(v >> 8);
                }
                System.IO.File.WriteAllBytes(path, b);
            }
            catch (Exception) { }
        }

        /// <summary>앞뒤 무음 제거. 앞쪽 무음 = 그대로 지연, 뒤쪽 무음 = 송신 시간 낭비</summary>
        public static float[] TrimSilence(float[] pcm, int sr, float thresh = 400f / 32768f, int padMs = 40)
        {
            int first = -1, last = -1;
            for (int i = 0; i < pcm.Length; i++)
                if (Mathf.Abs(pcm[i]) > thresh) { if (first < 0) first = i; last = i; }
            if (first < 0) return pcm;
            int pad = sr * padMs / 1000;
            int a = Mathf.Max(0, first - pad), b = Mathf.Min(pcm.Length, last + pad);
            var o = new float[b - a];
            Array.Copy(pcm, a, o, 0, o.Length);
            return o;
        }

        static float[] HumanParity(float[] pcm, int sr)
        {
            int lead = LeadMs.y > 0 ? sr * UnityEngine.Random.Range(LeadMs.x, LeadMs.y + 1) / 1000 : 0;
            var o = new float[lead + pcm.Length];
            // 말소리 부분(조용한 곳 빼고)의 크기를 재서 목표 크기로 맞춘다 (문장·목소리마다 크기가 달라도 일정하게)
            double sum = 0; int n = 0;
            for (int i = 0; i < pcm.Length; i++) { float a = Math.Abs(pcm[i]); if (a > 0.02f) { sum += a * a; n++; } }
            float rms = n > 0 ? (float)Math.Sqrt(sum / n) : 0f;
            float gain = (rms > 1e-4f ? Mathf.Clamp(TargetRms / rms, 0.5f, 8f) : 1f) * LocalGain;
            for (int i = 0; i < pcm.Length; i++) o[lead + i] = SoftClip(pcm[i] * gain);
            return o;
        }

        /// <summary>0.8 까지는 그대로, 그 위는 1 에 붙도록 부드럽게 누른다 (찢어지는 소리 없이 크게)</summary>
        static float SoftClip(float x)
        {
            const float k = 0.8f;
            float a = Math.Abs(x);
            if (a <= k) return x;
            float y = k + (1f - k) * (float)Math.Tanh((a - k) / (1f - k));
            return x < 0f ? -y : y;
        }
    }
}
