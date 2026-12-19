#if CTT_WHISPER
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using UnityEngine;
using Whisper;
using Whisper.Native;

namespace CTT.Bot.Speech
{
    /// <summary>
    /// 로컬 Whisper (whisper.unity = whisper.cpp). 목소리가 PC 밖으로 나가지 않고, 인터넷·한도와 상관없이 알아듣는다.
    /// 모델 파일: StreamingAssets/SpeechAI/whisper/*.bin (ggml 형식). 여러 개면 Preferred 순서로 고른다.
    /// 계산은 별도 스레드에서 돈다 (게임은 멈추지 않는다). 그래픽카드가 Vulkan 을 지원하면 GPU 로, 아니면 CPU 로.
    /// </summary>
    public static partial class LocalWhisper
    {
        /// <summary>시험용: 이 경로의 모델을 쓴다 (비우면 StreamingAssets 에서 찾는다)</summary>
        public static string ModelPathOverride = "";
        public static bool UseGpu = true;
        /// <summary>그래픽카드가 여러 개일 때 몇 번째를 쓸지 (0 = 기본, 보통 외장)</summary>
        public static int GpuDevice = 0;
        /// <summary>
        /// 짧은 말은 30초 창 전체를 보지 않게 줄여서 빠르게. 기본 끔 —
        /// 11/24 실제 녹음 20개로 재 보니 창을 줄이면 빨라지지만 많이 틀린다 (turbo GPU: 전체 0.41초·차이 9% / 절반 0.21초·17% / 4분의 1 0.11초·57%).
        /// </summary>
        public static bool ShortAudioSpeedup = false;
        /// <summary>준비할 때 재 본 한 마디 처리 시간(ms). 이 PC 에서 알아듣는 데 걸리는 시간의 기준</summary>
        public static float TypicalMs { get; private set; }
        /// <summary>이보다 오래 걸리는 PC 는 "느림"으로 본다 (그래픽카드 가속이 안 되는 PC). InGameAsr 가 예비 경로를 고를 때 쓴다</summary>
        public static float SlowMs = 2500f;
        public static bool Slow { get { return Ready && TypicalMs > SlowMs; } }
        /// <summary>글자마다의 확신(로그 확률) 평균이 이보다 낮은 조각은 버린다 — 숨소리·잡음에서 나온 환각</summary>
        public static float MinAvgLogProb = -1.0f;
        static readonly string[] Preferred = { "ggml-large-v3-turbo-q5_0.bin", "ggml-large-v3-turbo.bin", "ggml-small-q5_1.bin", "ggml-small.bin", "ggml-base-q5_1.bin", "ggml-base.bin" };

        static WhisperWrapper wrapper;
        static WhisperParams param;
        static bool loading, busy;
        public static string ModelName { get; private set; } = "";
        public static float LastMs { get; private set; }

        public static string ModelDir { get { return Path.Combine(Application.streamingAssetsPath, "SpeechAI", "whisper"); } }

        static string FindModel()
        {
            if (!string.IsNullOrEmpty(ModelPathOverride)) return File.Exists(ModelPathOverride) ? ModelPathOverride : null;
            if (!Directory.Exists(ModelDir)) return null;
            foreach (var n in Preferred) { string p = Path.Combine(ModelDir, n); if (File.Exists(p)) return p; }
            return Directory.GetFiles(ModelDir, "*.bin").OrderBy(x => x).FirstOrDefault();
        }

        public static void Unload()
        {
            wrapper = null; param = null; Ready = false; loading = false; busy = false;
            Describe = "로컬 Whisper 없음"; ModelName = "";
        }

        static IEnumerator WarmupImpl(Action<string> report)
        {
            if (Ready) yield break;
            if (loading) { while (loading) yield return null; yield break; }
            string path = FindModel();
            if (path == null) { Status = "모델 파일 없음 (" + ModelDir + ")"; yield break; }
            loading = true;
            try
            {
                if (report != null) report("듣기 모델 불러오는 중…");
                float t0 = Time.realtimeSinceStartup;
                var cp = WhisperContextParams.GetDefaultParams();
                cp.UseGpu = UseGpu;
                if (GpuDevice != 0) SetNativeContext(cp, "gpu_device", GpuDevice);
                Task<WhisperWrapper> task = WhisperWrapper.InitFromFileAsync(path, cp);
                while (!task.IsCompleted) yield return null;
                if (task.IsFaulted || task.Result == null)
                {
                    Status = "모델 불러오기 실패: " + (task.Exception != null ? task.Exception.GetBaseException().Message : Path.GetFileName(path));
                    Debug.LogWarning("[ASR] " + Status);
                    yield break;
                }
                wrapper = task.Result;
                param = WhisperParams.GetDefaultParams(WhisperSamplingStrategy.WHISPER_SAMPLING_GREEDY);
                param.Language = "ko";
                param.Translate = false;
                param.NoContext = true;        // 앞 문장에 끌려가지 않게
                param.SingleSegment = true;    // 버튼 누르고 한 말 = 한 조각
                param.EnableTokens = true;     // 글자마다의 확신을 받아서 환각을 거른다
                param.InitialPrompt = SpeechData.Text("asr_hint");
                param.ThreadsCount = Mathf.Clamp(SystemInfo.processorCount / 2, 2, 8);
                // 잡음을 받으면 같은 말을 끝없이 쓰거나(수 초~십수 초) 온도를 올려 여러 번 다시 푸는 일이 있다 → 길이 상한 + 다시 풀기 끔
                SetNative(param, "max_tokens", MaxTokens);
                SetNative(param, "temperature_inc", 0f);
                Whisper.Utils.LogUtils.Level = Whisper.Utils.LogLevel.Warning;   // 패키지의 자세한 로그는 끈다
                ModelName = Path.GetFileNameWithoutExtension(path).Replace("ggml-", "");

                // 첫 인식은 느리다 → 무음으로 한 번 돌려 둔다
                if (report != null) report("듣기 모델 데우는 중…");
                var warm = wrapper.GetTextAsync(new float[16000], 16000, 1, param);
                while (!warm.IsCompleted) yield return null;
                // 한 번 더 돌려서 이 PC 의 속도를 잰다 (30초 창을 통째로 보기 때문에 말 길이와 거의 상관없이 일정하다)
                var probe = new float[32000];
                var rnd = new System.Random(1);
                for (int i = 0; i < probe.Length; i++) probe[i] = (float)(rnd.NextDouble() - 0.5) * 0.02f;
                // 처음 한두 번은 그래픽카드 쪽 준비 때문에 느리게 나온다 (빌드에서 3.3초로 재졌는데 실제는 0.4초였다) → 두 번 돌려 뒤의 것을 잰다.
                // 첫 번째가 이미 아주 오래 걸리는 PC(가속 안 됨)는 한 번으로 끝낸다
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var timed = wrapper.GetTextAsync(probe, 16000, 1, param);
                while (!timed.IsCompleted) yield return null;
                TypicalMs = sw.ElapsedMilliseconds;
                if (TypicalMs < 6000f)
                {
                    sw.Restart();
                    timed = wrapper.GetTextAsync(probe, 16000, 1, param);
                    while (!timed.IsCompleted) yield return null;
                    TypicalMs = sw.ElapsedMilliseconds;
                }
                Ready = true;
                Describe = "Whisper " + ModelName + " (게임 내, 한 마디 약 " + (TypicalMs / 1000f).ToString("0.0") + "초" + (Slow ? " — 느림" : "") + ")";
                Status = "준비됨";
                Debug.Log("[ASR] 로컬 Whisper 준비됨 — " + ModelName + ", 불러오기 " + (Time.realtimeSinceStartup - t0).ToString("0.0") + "초, 한 마디 약 " + TypicalMs.ToString("0") + "ms, 스레드 " + param.ThreadsCount + ", GPU 요청 " + UseGpu);
            }
            finally { loading = false; }
        }

        /// <summary>한 마디에서 받아쓸 최대 토큰 수 (8초 송신 한도 × 한국어 기준으로 넉넉히)</summary>
        public static int MaxTokens = 80;
        /// <summary>ShortAudioSpeedup 일 때 창을 이보다 작게 줄이지는 않는다 (1500 = 30초 전체). 작을수록 빠르고 부정확</summary>
        public static int MinAudioCtx = 384;
        /// <summary>결과가 이상할 때 온도를 올려 다시 푸는 폭 (0 = 다시 풀지 않음 → 빠르지만 가끔 이상한 반복)</summary>
        public static float TemperatureInc = 0f;

        // 패키지가 밖으로 내놓지 않은 whisper.cpp 설정값을 바꾼다 (이름이 바뀌면 조용히 건너뛴다)
        static void SetNative(WhisperParams p, string field, object value)
        {
            try
            {
                var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public;
                var holder = typeof(WhisperParams).GetField("_param", flags);
                object native = holder.GetValue(p);
                var f = native.GetType().GetField(field, flags);
                if (f == null) { Debug.LogWarning("[ASR] whisper 설정 '" + field + "' 없음 (패키지 버전이 바뀜)"); return; }
                f.SetValue(native, value);
                holder.SetValue(p, native);
            }
            catch (Exception e) { Debug.LogWarning("[ASR] whisper 설정 '" + field + "' 실패: " + e.Message); }
        }

        static void SetNativeContext(WhisperContextParams p, string field, object value)
        {
            try
            {
                var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public;
                var holder = typeof(WhisperContextParams).GetField("_param", flags);
                object native = holder.GetValue(p);
                var f = native.GetType().GetField(field, flags);
                if (f == null) return;
                f.SetValue(native, value);
                holder.SetValue(p, native);
            }
            catch (Exception e) { Debug.LogWarning("[ASR] whisper 설정 '" + field + "' 실패: " + e.Message); }
        }

        static IEnumerator TranscribeImpl(float[] audio16k, Action<string> onText, Action<string> onError)
        {
            while (busy) yield return null;   // 모델 하나 → 한 번에 한 마디
            busy = true;
            try
            {
                float t0 = Time.realtimeSinceStartup;
                // whisper.cpp 는 1초보다 짧은 소리를 받지 않는다 → 뒤에 무음을 붙인다
                float[] samples = audio16k;
                if (samples.Length < 17600) { samples = new float[17600]; Array.Copy(audio16k, samples, audio16k.Length); }
                // 30초 창(1500칸) 중 실제 길이만큼만 본다 (+여유 1.5초). 너무 줄이면 정확도가 떨어져서 최소 384칸
                param.AudioCtx = ShortAudioSpeedup ? Mathf.Clamp(Mathf.CeilToInt((samples.Length / 16000f + 1.5f) * 50f), MinAudioCtx, 1500) : 0;
                SetNative(param, "temperature_inc", TemperatureInc);
                Task<WhisperResult> task = wrapper.GetTextAsync(samples, 16000, 1, param);
                while (!task.IsCompleted) yield return null;
                if (task.IsFaulted || task.Result == null)
                {
                    onError("로컬 Whisper 실패" + (task.Exception != null ? ": " + task.Exception.GetBaseException().Message : ""));
                    yield break;
                }
                var sb = new StringBuilder();
                foreach (var seg in task.Result.Segments)
                {
                    if (seg.Tokens != null && seg.Tokens.Length > 0)
                    {
                        float sum = 0f; int n = 0;
                        foreach (var tk in seg.Tokens) if (!tk.IsSpecial) { sum += tk.ProbLog; n++; }
                        if (n > 0 && sum / n < MinAvgLogProb) continue;   // 자신 없는 조각 = 잡음에서 나온 말
                    }
                    sb.Append(seg.Text);
                }
                LastMs = (Time.realtimeSinceStartup - t0) * 1000f;
                TypicalMs = 0.5f * TypicalMs + 0.5f * LastMs;   // 실제로 걸린 시간으로 계속 고친다
                Describe = "Whisper " + ModelName + " (게임 내, 한 마디 약 " + (TypicalMs / 1000f).ToString("0.0") + "초" + (Slow ? " — 느림" : "") + ")";
                onText(sb.ToString().Trim());
            }
            finally { busy = false; }
        }
    }
}
#endif
