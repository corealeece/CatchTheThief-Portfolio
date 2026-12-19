using System;
using System.Collections;
using System.Text;
using CTT.Voice;
using UnityEngine;
using UnityEngine.Networking;

namespace CTT.Bot.Speech
{
    /// <summary>
    /// 대사 텍스트 → 파이썬 SpeechAI 서버(/tts) → PCM (설계 4.4.5 TtsClient, BOT-208)
    /// </summary>
    public class TtsClient : MonoBehaviour
    {
        public string serverUrl = "http://127.0.0.1:8765";
        [Tooltip("봇마다 다르게: ko-KR-InJoonNeural(남) / ko-KR-SunHiNeural(여)")]
        public string voice = "ko-KR-InJoonNeural";
        public string rate = "+0%";
        public string pitch = "+0Hz";
        [Tooltip("비우면 기본 목소리. 넣으면 서버가 그 페르소나 카드의 목소리로 말한다 (DialogueGenerator.TtsPersona)")]
        public string personaId = "";
        [Tooltip("10/24 시연: 넣으면 로컬 Supertonic 목소리를 강제 (F4 = 여자, M4 = 남자 — 보이스 체인저 참고 목소리와 같음). 비우면 페르소나 목소리")]
        public string localVoice = "";

        [Serializable]
        class TtsRequest { public string text; public string voice; public string rate; public string pitch; public string persona_id; public string local_voice; }

        /// <summary>코루틴. 성공하면 onDone(pcm, sampleRate, 서버TTS시간ms), 실패하면 onError(메시지)</summary>
        public IEnumerator Synthesize(string text, Action<float[], int, float> onDone, Action<string> onError, bool background = false)
        {
            if (SpeechBackend.InGame)   // 게임 안에서 직접 (파이썬 서버 없이) — InGame/InGameTts.cs
            {
                yield return SafeCoroutine.Run(InGameTts.Synthesize(text, personaId ?? "", localVoice ?? "", onDone, onError, background),
                                               e => { Debug.LogException(e); onError?.Invoke("게임 내 TTS 오류: " + e.Message); });
                yield break;
            }
            string json = JsonUtility.ToJson(new TtsRequest
                { text = text, voice = voice, rate = rate, pitch = pitch, persona_id = personaId ?? "", local_voice = localVoice ?? "" });

            using (var req = new UnityWebRequest(serverUrl + "/tts", "POST"))
            {
                req.uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(json));
                req.downloadHandler = new DownloadHandlerBuffer();
                req.SetRequestHeader("Content-Type", "application/json");
                req.timeout = 30;   // Gemini TTS 가 느릴 때 5~15초 걸림. 필러는 서버 캐시로 두 번째부터 즉시

                yield return req.SendWebRequest();

                if (req.result != UnityWebRequest.Result.Success)
                {
                    onError?.Invoke($"{req.error} {req.downloadHandler?.text}");
                    yield break;
                }

                byte[] bytes = req.downloadHandler.data;
                int sampleRate = int.TryParse(req.GetResponseHeader("X-Sample-Rate"), out int sr) ? sr : 24000;
                float.TryParse(req.GetResponseHeader("X-Tts-Ms"), out float ttsMs);

                var pcm = new float[bytes.Length / 2];
                Pcm16Encoder.Decode(bytes, 0, pcm, pcm.Length); // 음성 시스템에 있는 변환기 재사용
                onDone?.Invoke(pcm, sampleRate, ttsMs);
            }
        }
    }
}
