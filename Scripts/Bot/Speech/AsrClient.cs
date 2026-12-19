using System;
using System.Collections;
using CTT.Voice;
using UnityEngine;
using UnityEngine.Networking;

namespace CTT.Bot.Speech
{
    [Serializable]
    public class AsrResult
    {
        public string text;
        public float asrMs;
        public float seconds;
        public string device;
    }

    /// <summary>받은 무전(16kHz PCM) → 텍스트 (설계 4.4.5 AsrClient, BOT-206)</summary>
    public class AsrClient : MonoBehaviour
    {
        public string serverUrl = "http://127.0.0.1:8765";

        public IEnumerator Transcribe(float[] pcm16k, Action<AsrResult> onDone, Action<string> onError)
        {
            if (SpeechBackend.InGame)   // 게임 안에서 직접 (파이썬 서버 없이) — InGame/InGameAsr.cs
            {
                yield return SafeCoroutine.Run(InGameAsr.Transcribe(pcm16k, onDone, onError),
                                               e => { Debug.LogException(e); onError?.Invoke("게임 내 음성 인식 오류: " + e.Message); });
                yield break;
            }
            // float → int16 바이트 (음성 시스템에 있는 인코더 재사용)
            var bytes = new byte[pcm16k.Length * 2];
            Pcm16Encoder.Encode(pcm16k, pcm16k.Length, bytes, 0);

            using (var req = new UnityWebRequest(serverUrl + "/asr", "POST"))
            {
                req.uploadHandler = new UploadHandlerRaw(bytes);
                req.downloadHandler = new DownloadHandlerBuffer();
                req.SetRequestHeader("Content-Type", "application/octet-stream");
                req.timeout = 20;

                yield return req.SendWebRequest();

                if (req.result != UnityWebRequest.Result.Success)
                {
                    onError?.Invoke($"{req.error} {req.downloadHandler?.text}");
                    yield break;
                }
                onDone?.Invoke(JsonUtility.FromJson<AsrResult>(req.downloadHandler.text));
            }
        }
    }
}