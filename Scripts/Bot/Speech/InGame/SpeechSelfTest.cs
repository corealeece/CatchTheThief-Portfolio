using System;
using System.Collections;
using UnityEngine;

namespace CTT.Bot.Speech
{
    /// <summary>
    /// 게임 내 AI 자가 점검. 실행 인자 -ctt-speech-selftest 를 주면 게임이 켜지자마자
    /// 말하기 → (그 소리를) 듣기 → 생각 을 한 번씩 돌리고 결과를 로그에 남긴다. -ctt-dev-autoquit 를 같이 주면 끝나고 꺼진다.
    /// 새 PC·빌드에서 "파이썬 서버 없이 되는지"를 게임을 직접 하지 않고 확인하는 용도.
    /// 예) CatchTheThief.exe -ctt-speech-selftest -ctt-dev-autoquit -logFile selftest.log
    /// </summary>
    public class SpeechSelfTest : MonoBehaviour
    {
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Boot()
        {
            if (Array.IndexOf(Environment.GetCommandLineArgs(), "-ctt-speech-selftest") < 0) return;
            var go = new GameObject("SpeechSelfTest");
            DontDestroyOnLoad(go);
            go.AddComponent<SpeechSelfTest>();
        }

        IEnumerator Start()
        {
            Application.runInBackground = true;
            float t0 = Time.realtimeSinceStartup;
            Debug.Log("[SelfTest] 시작 — " + SystemInfo.processorType + " / " + SystemInfo.graphicsDeviceName + " / 메모리 " + SystemInfo.systemMemorySize + "MB");
            yield return SpeechBackend.Warmup(s => Debug.Log("[SelfTest] " + s));
            Debug.Log("[SelfTest] 준비 " + (Time.realtimeSinceStartup - t0).ToString("0.0") + "초 — " + SpeechBackend.Summary);

            float[] pcm = null; int sr = 0; string err = null; float ttsMs = 0f;
            yield return SafeCoroutine.Run(InGameTts.Synthesize("야 다들 지금 어디야, 은행으로 모이자", "p01", "", (p, s, m) => { pcm = p; sr = s; ttsMs = m; }, e => err = e), e => err = e.Message);
            Debug.Log(pcm != null ? "[SelfTest] 말하기 OK — " + ttsMs.ToString("0") + "ms, " + (pcm.Length / (float)sr).ToString("0.0") + "초 소리" : "[SelfTest] 말하기 실패 — " + err);

            if (pcm != null)
            {
                int n = (int)(pcm.Length * 16000L / sr);
                var lo = new float[n];
                for (int i = 0; i < n; i++)
                {
                    double p = i * (double)sr / 16000;
                    int a = (int)p, b = Math.Min(a + 1, pcm.Length - 1);
                    lo[i] = (float)(pcm[a] + (pcm[b] - pcm[a]) * (p - a)) * 2f;
                }
                AsrResult ar = null; err = null;
                yield return SafeCoroutine.Run(InGameAsr.Transcribe(lo, x => ar = x, e => err = e), e => err = e.Message);
                Debug.Log(ar != null ? "[SelfTest] 듣기 OK — " + ar.asrMs.ToString("0") + "ms, '" + ar.text + "' (" + ar.device + ")" : "[SelfTest] 듣기 실패 — " + err);
            }

            SpeechResult r = null; err = null;
            yield return SafeCoroutine.Run(InGameDialogue.Reply("도둑. 은행 근처. 경찰 안 보임.", "야 너 지금 어디야", new string[0], "tobe", "p01", "selftest", x => r = x, e => err = e), e => err = e.Message);
            Debug.Log(r != null ? "[SelfTest] 생각 OK — " + r.llmMs.ToString("0") + "ms, '" + r.say + "' (" + r.model + ")" : "[SelfTest] 생각 실패 — " + err);

            Debug.Log("[SelfTest] 끝 (" + (Time.realtimeSinceStartup - t0).ToString("0.0") + "초)");
            if (Array.IndexOf(Environment.GetCommandLineArgs(), "-ctt-dev-autoquit") >= 0) { yield return new WaitForSecondsRealtime(0.5f); Application.Quit(); }
        }
    }
}
