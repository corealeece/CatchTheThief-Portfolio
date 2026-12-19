using System;
using System.Collections;
using UnityEngine;

namespace CTT.Bot.Speech
{
    /// <summary>
    /// 봇의 듣기·생각·말하기를 어디서 돌릴지.
    ///   InGame = true  : 게임 안에서 전부 (파이썬 서버 불필요) — 누가 방을 만들어도 그 PC 의 게임이 돌린다
    ///   InGame = false : 예전 방식, 파이썬 SpeechAI 서버(127.0.0.1:8765)
    /// VoiceConfig.speechInGame 으로 고른다. 실행 인자 -ctt-speech-server 를 주면 그 실행만 서버 방식 (비교·예비용).
    /// </summary>
    public static class SpeechBackend
    {
        static bool inGame = true, argRead, forceServer;

        public static bool InGame
        {
            get
            {
                if (!argRead)
                {
                    argRead = true;
                    forceServer = Array.IndexOf(Environment.GetCommandLineArgs(), "-ctt-speech-server") >= 0;
                }
                return inGame && !forceServer;
            }
            set { inGame = value; }
        }

        public static bool Ready { get; private set; }
        public static string Status { get; private set; } = "";

        /// <summary>게임 안 엔진 준비 (모델 불러오기). 여러 번 불러도 된다. report 로 진행 상황을 알린다</summary>
        public static IEnumerator Warmup(Action<string> report)
        {
            if (Ready) yield break;
            Action<string> say = s => { Status = s; if (report != null) report(s); };
            say("게임 내 AI 준비 중…");
            if (SpeechData.Root.Count == 0) say("대사 규칙 파일을 못 읽음: " + SpeechData.LoadError);
            yield return InGameAsr.Warmup(say);
            yield return InGameTts.Warmup(say);
            Ready = true;
            Status = Summary;
            Debug.Log("[SpeechBackend] " + Status);
        }

        public static string Summary
        {
            get
            {
                return "게임 내 AI — 생각: " + (GeminiApi.Available ? "Gemini (" + GeminiApi.Source + ")" : "키 없음")
                       + " / 듣기: " + InGameAsr.Describe + " / 말하기: " + InGameTts.Describe;
            }
        }
    }
}
