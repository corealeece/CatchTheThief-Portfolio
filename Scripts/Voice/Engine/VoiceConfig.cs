using System;
using System.IO;
using UnityEngine;

namespace CTT.Voice
{
    /// <summary>
    /// 설계명세서 2.3.4 VoiceConfig — 음성 수치를 코드에서 분리 (G-5, NFR-701).
    /// 런타임에는 VoiceSystem 이 복제본을 만들어 쓰므로 에셋 원본은 바뀌지 않는다.
    /// </summary>
    [CreateAssetMenu(menuName = "CTT/Voice Config", fileName = "VoiceConfig")]
    public class VoiceConfig : ScriptableObject
    {
        [Header("캡처 (VOI-201~209)")]
        [Tooltip("음성 인식 모델 표준 입력 (VOI-205)")] public int sampleRate = 16000;
        [Tooltip("음성 코덱 표준 단위 (VOI-203) → 16kHz 에서 320 샘플")] public int frameMs = 20;
        [Tooltip("발화 감지 임계값. 실측: 침묵 0.002~0.004 / 발화 0.13~0.26 (VOI-209)")] public float rmsThreshold = 0.02f;
        [Tooltip("임계값 아래로 떨어진 뒤에도 이 시간만큼 계속 송신 (말끝 잘림 방지)")] public int vadHangoverMs = 240;
        [Tooltip("켜면 주변 소음(바닥 레벨)을 추적해 임계값을 낮춰 잡는다. rmsThreshold 는 상한이 된다.\n노트북 내장 마이크처럼 입력이 작은 장치에서 말이 잘려 나가는 것을 막는다.")]
        public bool adaptiveThreshold = true;
        [Tooltip("목소리가 감지되면 그 직전 구간도 같이 보낸다 (자음 앞부분이 임계값보다 작아 잘리는 것 방지)")]
        public int vadPreRollMs = 100;
        [Tooltip("적응형 임계값 = 바닥 레벨 × 이 배수")] public float noiseFloorMultiplier = 3.5f;
        [Tooltip("적응형 임계값의 하한")] public float minRmsThreshold = 0.004f;
        [Tooltip("비워두면 OS 기본 장치")] public string micDevice = "";

        [Header("보이스 스킨 — 전원 음성 변조 (사람·봇 공통)")]
        [Tooltip("끄면 사람은 원래 목소리로 나간다 → 아는 사이끼리는 목소리만으로 봇을 가려낼 수 있다")]
        public bool voiceSkinEnabled = true;
        [Tooltip("슬롯 0~4 의 음높이 이동(반음). 슬롯마다 다르게 해서 화자끼리는 구분되게 한다")]
        public float[] skinSemitones = { -3f, 2f, -1.5f, 3.5f, -4.5f };
        [Tooltip("문장 안 억양(오르내림) 폭. 1 = 원래대로, 0.5 = 절반, 0 = 완전 단조. 사람·AI 억양 차이(AI 특유의 낭독 억양)를 줄인다")]
        [Range(0f, 1f)] public float intonationKeep = 0.5f;

        [Header("목표 높이 맞추기 — 사람·AI 공통 (원래 목소리 높낮이 차이를 지운다)")]
        [Tooltip("켜면 슬롯별 '반음 이동' 대신, 말하는 사람의 평균 높이를 아래 목표 높이로 끌어다 놓는다. 사람이든 AI든 같은 슬롯이면 같은 높이가 된다")]
        public bool pitchNormalize = true;
        [Tooltip("슬롯 0~4 의 목표 평균 높이(Hz). 전부 같게 = 모두 같은 높이. 다르게 하면 5명이 서로 다른 목소리처럼 들린다")]
        public float[] skinTargetF0 = { 150f, 150f, 150f, 150f, 150f };
        [Tooltip("억양 폭 목표(표준편차, 반음). 사람·AI 모두 이 폭으로 맞춘다. 0 이면 intonationKeep 비율만 쓴다")]
        public float intonationTargetSemitones = 1.0f;

        [Header("재생 지연 이원화 (VOI-402) — 합계가 전원에게 동일 적용")]
        [Tooltip("네트워크 흔들림 흡수 최소 여유")] public int networkJitterMs = 60;
        [Tooltip("무전 중계 연출 겸 AI 사고 시간 은폐")] public int radioRelayMs = 900;

        [Header("릴레이 (VOI-301~306)")]
        public string relayHost = "127.0.0.1";
        public int relayPort = 27850;
        [Tooltip("슬롯 배정 재요청 주기")] public int slotRetryMs = 500;
        [Tooltip("슬롯 유지 keep-alive 주기")] public int keepAliveMs = 3000;
        [Tooltip("keep-alive 미수신 누적 허용 횟수 (릴레이 쪽 회수 기준)")] public int keepAliveMissLimit = 3;

        [Header("무전 채널 정책 (VOI-106~108) — 사람·봇 공통")]
        public float cooldownSec = 15f;
        public float maxTransmitSec = 8f;
        public float quickChatMinGapSec = 0.5f;

        [Header("무전 음색 (VOI-406~408)")]
        [Tooltip("끄면 무전 필터·잡음·스퀠치 없이 받은 소리 그대로 재생 (보이스 체인저 확인용). 플레이 전에 바꿀 것")]
        public bool radioEffect = true;
        [Tooltip("고품질 리샘플링 (마이크 48k→16k, 재생 16k→48k 를 윈도 sinc 필터로). 끄면 예전 선형 보간 — '쉬익'·쇳소리 원인 비교용. 플레이 전에 바꿀 것")]
        public bool hqResample = true;
        public float highPassHz = 300f;
        public float lowPassHz = 3000f;
        [Range(1f, 6f)] public float drive = 2.2f;
        [Tooltip("켜면 목소리는 건드리지 않고 지지직(잡음 베드·스퀠치·가끔 지글거림)만 섞는다 — 11/13 팀 결정: 무전은 목소리를 바꾸지 않는다. 끄면 예전 무전 필터(300~3000Hz + 소프트 클립)")]
        public bool radioCrackleOnly = true;
        [Tooltip("가끔 나는 지글거림 크기")][Range(0f, 0.2f)] public float crackleLevel = 0.05f;
        [Range(0f, 0.05f)] public float noiseBed = 0.012f;
        [Range(0f, 0.5f)] public float squelchLevel = 0.18f;
        public int squelchOpenMs = 70;
        public int squelchCloseMs = 170;
        [Range(0f, 2f)] public float voiceVolume = 1f;

        [Header("퀵챗 프리셋 8종 (VOI-102)")]
        public string[] quickChatPresets =
        {
            "도둑 발견!", "지원 바람", "여긴 안전하다", "추격 중!",
            "은행 쪽으로 간다", "잠깐 대기", "알겠다", "아니다, 틀렸다",
        };

        [Header("계측 (NFR-801~804) — 배포 빌드에서는 끔")]
        public bool writeMetricsCsv = false;
        public bool writeLatencyCsv = false;

        public int FrameSamples => sampleRate * frameMs / 1000;
        public int TotalDelayMs => networkJitterMs + radioRelayMs;
    }

    /// <summary>
    /// 설계명세서 2.6 settings.json 의 "voice" 항목. radioRelayMs 를 0/450/900/1350 으로
    /// 바꿔가며 탐지율을 측정하는 보조 실험을 재빌드 없이 하기 위해 파일로 노출한다.
    /// </summary>
    public static class VoiceSettingsFile
    {
        [Serializable] class VoiceSection { public string micDevice = ""; public int networkJitterMs = -1; public int radioRelayMs = -1; }
        [Serializable] class Root { public VoiceSection voice = null; }

        public static string FilePath => Path.Combine(Application.persistentDataPath, "settings.json");

        public static bool ApplyTo(VoiceConfig cfg)
        {
            try
            {
                if (!File.Exists(FilePath)) return false;
                var root = JsonUtility.FromJson<Root>(File.ReadAllText(FilePath));
                if (root == null || root.voice == null) return false;
                if (!string.IsNullOrEmpty(root.voice.micDevice)) cfg.micDevice = root.voice.micDevice;
                if (root.voice.networkJitterMs >= 0) cfg.networkJitterMs = root.voice.networkJitterMs;
                if (root.voice.radioRelayMs >= 0) cfg.radioRelayMs = root.voice.radioRelayMs;
                Debug.Log($"[Voice] settings.json 적용: mic='{cfg.micDevice}', jitter={cfg.networkJitterMs}ms, relay={cfg.radioRelayMs}ms");
                return true;
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[Voice] settings.json 읽기 실패 — 에셋 기본값 사용: {e.Message}");
                return false;
            }
        }
    }
}
