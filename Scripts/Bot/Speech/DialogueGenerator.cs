using System;
using System.Collections;
using System.Collections.Generic;
using System.Text;
using UnityEngine;
using UnityEngine.Networking;

namespace CTT.Bot.Speech
{
    /// <summary>
    /// AS-IS = 지금까지 방식 (프롬프트만, 기억 없음)
    /// TO-BE = 인격체 방식 (페르소나 카드 + 기억 write-back) — 서버 persona_memory.py
    /// </summary>
    public enum SpeechMode { AsIs, ToBe }

    /// <summary>TO-BE 에서 이번 대답으로 새로 기억한 사실 (scope: permanent / day / match)</summary>
    [Serializable]
    public class MemoryFact
    {
        public string text;
        public string scope;
    }

    /// <summary>파이썬 서버의 발화 결과. 형식은 노션 「자연어처리 구현 계획」 3장과 동일.</summary>
    [Serializable]
    public class SpeechResult
    {
        public string action;      // "radio" / "quickchat" / "silent"
        public string say;         // 무전으로 할 말
        public int quickChatId;    // 0~7, 없으면 -1
        public string reason;      // 디버깅용 — 게임에는 안 나감
        public string model;
        public float llmMs;
        public string tone;            // 감정 (평범/급함/짜증/놀람/장난/피곤)
        public string mode;            // "asis" / "tobe"
        public MemoryFact[] newFacts;  // TO-BE: 이번에 새로 기억한 것 (없으면 빈 배열)
        public string engage;          // 11/26 대화 계속: "stay"(멈춰 서서 계속 얘기) / "leave"(짧게 받고 하던 일로 — 바쁨·나중에·거절)
        public string order;           // 11/18 지시 판단: none / come / follow / wait / cancel / zone:구역이름 (말 규칙이 놓친 지시를 행동 AI 에)
    }

    /// <summary>상황 → 대사 (설계 4.4.5 DialogueGenerator, BOT-207)</summary>
    public class DialogueGenerator : MonoBehaviour
    {
        public string serverUrl = "http://127.0.0.1:8765";

        [Header("인격체 (AS-IS / TO-BE)")]
        [Tooltip("AsIs = 기존 방식(기억 없음) / ToBe = 페르소나 + 기억")]
        public SpeechMode mode = SpeechMode.ToBe;
        [Tooltip("Tools/SpeechAI/personas/<id>.json")]
        public string personaId = "p01";
        [Tooltip("이번 판 id. 비워두면 플레이 시작 시각으로 자동 생성 → '이번 판' 기억이 판마다 나뉜다")]
        public string matchId = "";

        // 서버 personas 폴더와 맞출 것 (디버그 표시용)
        public static readonly string[] Personas = { "p01", "p02", "p03", "p04" };
        public static readonly string[] PersonaNames = { "민수", "지훈", "수아", "예린" };
        static readonly bool[] PersonaFemale = { false, false, true, true };

        /// <summary>페르소나 카드의 gender 와 맞춘다 → 보이스 체인저 가면(여/남) 선택에 쓴다</summary>
        public static bool IsFemale(string id) { int i = Array.IndexOf(Personas, id); return i >= 0 && PersonaFemale[i]; }

        void Awake()
        {
            if (string.IsNullOrEmpty(matchId)) matchId = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        }

        public string PersonaName
        {
            get { int i = Array.IndexOf(Personas, personaId); return i >= 0 ? PersonaNames[i] : personaId; }
        }

        public string ModeLabel => mode == SpeechMode.ToBe ? $"TO-BE ({personaId} {PersonaName})" : "AS-IS";

        /// <summary>TTS 목소리용 페르소나 id. AS-IS 는 기본 목소리(빈 문자열)</summary>
        public string TtsPersona => mode == SpeechMode.ToBe ? personaId : "";

        public void ToggleMode() => mode = mode == SpeechMode.ToBe ? SpeechMode.AsIs : SpeechMode.ToBe;

        public void NextPersona()
        {
            int i = Array.IndexOf(Personas, personaId);
            personaId = Personas[(i + 1) % Personas.Length];
        }

        [Serializable]
        class ReplyRequest
        {
            public string situation; public string heard; public string[] history;
            public string mode; public string persona_id; public string match_id;
        }

        /// <summary>11/27: 먼저 할 말 미리 준비 (게임 안 AI 만). kinds = (일 이름, 설명) → 일 이름별 한마디</summary>
        public IEnumerator Prepare(string situation, string[] history, IList<KeyValuePair<string, string>> kinds,
                                   Action<Dictionary<string, string>> onDone, Action<string> onError)
        {
            if (!SpeechBackend.InGame || mode != SpeechMode.ToBe) { onError?.Invoke("게임 안 AI(TO-BE)일 때만"); yield break; }
            string h = history != null && history.Length > 0 ? string.Join(" / ", history) : "";
            yield return SafeCoroutine.Run(InGameDialogue.Prepare(situation, h, personaId, kinds, onDone, onError),
                                           e => { Debug.LogException(e); onError?.Invoke("미리 준비 오류: " + e.Message); });
        }

        /// <param name="onEarlySay">(게임 안 + 흘려받기) 대사가 먼저 나오면 바로 알려 준다 — 목소리를 미리 만들 수 있다. 최종 결과는 onDone</param>
        public IEnumerator Generate(string situation, string heard, string[] history,
                                    Action<SpeechResult> onDone, Action<string> onError, Action<string> onEarlySay = null)
        {
            if (SpeechBackend.InGame)   // 게임 안에서 직접 (파이썬 서버 없이) — InGame/InGameDialogue.cs
            {
                yield return SafeCoroutine.Run(InGameDialogue.Reply(situation, heard, history, mode == SpeechMode.ToBe ? "tobe" : "asis", personaId, matchId, onDone, onError, onEarlySay),
                                               e => { Debug.LogException(e); onError?.Invoke("게임 내 대사 생성 오류: " + e.Message); });
                yield break;
            }
            string json = JsonUtility.ToJson(new ReplyRequest
            {
                situation = situation,
                heard = heard ?? "",
                history = history ?? new string[0],
                mode = mode == SpeechMode.ToBe ? "tobe" : "asis",
                persona_id = personaId,
                match_id = matchId,
            });

            using (var req = new UnityWebRequest(serverUrl + "/reply", "POST"))
            {
                req.uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(json));
                req.downloadHandler = new DownloadHandlerBuffer();
                req.SetRequestHeader("Content-Type", "application/json");
                req.timeout = 15;

                yield return req.SendWebRequest();

                if (req.result != UnityWebRequest.Result.Success)
                {
                    onError?.Invoke($"{req.error} {req.downloadHandler?.text}");
                    yield break;
                }
                var result = JsonUtility.FromJson<SpeechResult>(req.downloadHandler.text);
                if (result.newFacts == null) result.newFacts = new MemoryFact[0];
                onDone?.Invoke(result);
            }
        }
    }
}
