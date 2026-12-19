using UnityEngine;

namespace CatchTheThief.Voice
{
    /// <summary>
    /// 음성 파라미터 (설계 2.3.4 VoiceConfig). 무전 쿨다운·1회 송신 제한·퀵챗 최소 간격은 게임 규칙이라 Game의 TimerTable에 있고,
    /// VoiceSystem.Init 때 함께 넘겨받는다.
    /// 실제 소리를 내는 엔진(Assets/Scripts/Voice/Engine, NaturalLanguage_project 에서 가져옴)의 세부 설정은 engine 에셋에 있고,
    /// 여기 있는 지연·릴레이 값이 그 위에 덮어써진다 (게임 쪽 값이 우선).
    /// </summary>
    [CreateAssetMenu(fileName = "VoiceConfig", menuName = "CatchTheThief/Data/Voice Config")]
    public class VoiceConfig : ScriptableObject
    {
        [Tooltip("VOI-205 음성 인식 모델 표준 입력")] public int sampleRate = 16000;
        [Tooltip("VOI-203 프레임 길이 (ms)")] public int frameMs = 20;
        [Tooltip("VOI-203 프레임당 샘플 수")] public int frameSamples = 320;
        [Tooltip("VOI-402 네트워크 흔들림 흡수 (ms)")] public int networkJitterMs = 60;
        [Tooltip("VOI-402 무전 중계 연출 지연 (ms). 10/24 결정: 일부러 넣던 지연은 없앰 → 0. 예전 값 900")] public int radioRelayMs = 0;
        [Tooltip("VOI-209 발화 감지 RMS 임계값 (적응형의 상한)")] public float rmsThreshold = 0.02f;
        [Tooltip("VOI-303 슬롯 참가 재요청 간격 (ms)")] public int slotRetryMs = 500;
        [Tooltip("VOI-304 keep-alive 주기 (ms)")] public int keepAliveMs = 3000;
        [Tooltip("VOI-108 동일 퀵챗 연속 허용 횟수 (잠정값)")] public int quickChatMaxRepeat = 3;

        [Header("음성 엔진 (Assets/Scripts/Voice/Engine)")]
        [Tooltip("엔진 설정 에셋 → Assets/Data/Voice/VoiceEngineConfig. 비우면 소리 없이 규칙만 동작한다")]
        public CTT.Voice.VoiceConfig engine;
        [Tooltip("목소리 가면(LLVC 모델) 목록 → Assets/Data/Voice/Models/VoiceMasks/VoiceMaskLibrary")]
        public CTT.Voice.VoiceMaskLibrary masks;
        [Tooltip("보이스 체인저 켬. GPU 변환 서버(Seed-VC)가 떠 있으면 그걸 쓰고, 없으면 CPU 모델(LLVC)로 자동 전환")]
        public bool voiceChanger = true;
        [Tooltip("처음 목소리를 남자로 (끄면 여자)")] public bool maleVoice = false;
        [Tooltip("CPU 여자 목소리 모델 id (VoiceMaskLibrary 의 id 또는 가면 이름)")] public string femaleMask = "cv2_night_80k";
        [Tooltip("CPU 남자 목소리 모델 id")] public string maleMask = "m1_MBK";

        [Header("가면 목소리 무작위 배정 (Beatrice)")]
        [Tooltip("Beatrice 목소리 목록 → Assets/Data/Voice/Models/Beatrice/BeatriceVoiceLibrary")]
        public CTT.Voice.BeatriceVoiceLibrary beatriceVoices;
        [Tooltip("게임을 시작할 때 플레이어(슬롯)마다 Beatrice 목소리를 하나씩 무작위로 준다 — 사람·봇 공통, 판마다 새로. 끄면 위의 여자/남자 설정(LLVC·Seed-VC)을 쓴다")]
        public bool randomVoicePerPlayer = true;
        [Tooltip("Beatrice 출력 대기 시간 (ms). 소리가 끊기면 늘린다 (90~120). 이 값 + 모델 앞보기 15ms (11/26 낮은 지연 20ms 블록 모델) = 말하고 나서 변환된 소리가 나가기까지")]
        [Range(40, 300)] public int beatriceLatencyMs = 70;
        [Tooltip("온라인 방에서 쓰는 수신 여유(ms). 음성이 게임 연결을 타고 와서 화면 프레임 간격만큼 도착이 흔들린다 — networkJitterMs 보다 크면 이 값을 쓴다. 끊기면 올리고, 지연이 거슬리면 내린다")]
        [Range(40, 300)] public int onlineJitterMs = 120;

        [Header("릴레이 (VOI-301~306)")]
        [Tooltip("이 PC 가 음성 릴레이를 연다 — 호스트 또는 혼자 테스트. 참가자 PC 는 끄고 relayHost 에 호스트 IP 를 적는다")]
        public bool hostRelay = true;
        [Tooltip("개발용: 내 목소리를 나에게 되돌려 준다 (혼자 테스트·왕복 지연 측정). 켜 두면 무전할 때 내 목소리가 나한테 다시 들린다 — 실제 플레이는 끔")]
        public bool relayEcho = false;
        [Tooltip("릴레이 주소. 비우면 엔진 설정값(127.0.0.1). 참가자는 호스트 IP")] public string relayHost = "";
        public int relayPort = 27850;

        [Header("대면(가까이) 음성 — 11/14 팀 결정: 가까이선 그냥 말하기, 멀면 무전(V)")]
        [Tooltip("V 를 안 누르고 말하면 가까운 사람에게 들린다 (키 없이, 쿨다운 없음). 멀수록 작게, 왼쪽/오른쪽 방향도")]
        public bool proximityVoice = true;
        [Tooltip("이 거리(m) 안은 가장 크게")] public float proximityFullDist = 3f;
        [Tooltip("이 거리(m)부터는 안 들림")] public float proximityMaxDist = 20f;
        [Tooltip("등 뒤에서 말하면 이만큼만 (1 = 그대로)")] [Range(0.3f, 1f)] public float proximityBehindGain = 0.75f;
        [Tooltip("방향감: 반대쪽 귀를 얼마나 줄일지 (0 = 방향 없음)")] [Range(0f, 1f)] public float proximityPanDepth = 0.6f;
        [Tooltip("같은 편이 이 거리(m) 안에서 무전하면 무전기 소리 대신 옆 사람 목소리로 들린다")] public float radioDirectDist = 5f;
        [Tooltip("상대 편도 가까이 있으면 무전하는 사람의 목소리가 들린다 (무전기 소리가 아니라 그 사람 목소리, 거리만큼 작게)")]
        public bool radioHeardNearby = true;
        [Tooltip("스피커로 다른 사람 목소리가 나오는 동안은 가까이 송신을 새로 열지 않는다 (스피커 소리가 마이크로 다시 들어가 봇끼리 되울리는 것 방지). 헤드셋이면 꺼도 됨")]
        //   11/28: 기본 끔 — 디스코드처럼 누가 말하고 있어도 같이 말할 수 있게 (켜 두면 봇·팀원이 말하는 동안 내 말이 통째로 안 나갔다).
        //   스피커로 나간 봇 목소리가 마이크로 다시 들어와도 봇은 자기들이 방금 한 말과 같으면 무시한다 (BotVoice 되울림 거르기)
        public bool proximityHalfDuplex = false;
        [Tooltip("봇이 가까이 말을 '들었다'고 보는 최소 크기 (NearGain 기준)")] [Range(0.02f, 0.5f)] public float botHearGain = 0.12f;

        /// <summary>거리 → 가까이 말 크기 0~1 (가득 → (1-x)^1.5 로 줄어 최대 거리에서 0)</summary>
        public float NearGain(float dist)
        {
            if (dist <= proximityFullDist) return 1f;
            if (dist >= proximityMaxDist) return 0f;
            float x = (dist - proximityFullDist) / Mathf.Max(0.01f, proximityMaxDist - proximityFullDist);
            return Mathf.Pow(1f - x, 1.5f);
        }

        /// <summary>이 거리에서 가까이 말이 알아들을 만큼 들리는가 (봇 귀)</summary>
        public bool HearsNear(float dist) { return NearGain(dist) >= botHearGain; }

        [Header("봇 발화 서버 (SpeechAI)")]
        [Tooltip("봇이 있으면 게임이 SpeechAI 서버를 알아서 켠다 (이미 켜져 있으면 그대로 씀). 에디터에서는 Play 를 멈춰도 켜 둔 채로, 에디터를 닫을 때 끈다")]
        public bool autoStartSpeechServer = true;
        [Tooltip("봇의 듣기·생각·말하기를 게임 안에서 돌린다 (파이썬 서버 불필요 — 누가 방을 만들어도 된다). 끄면 예전처럼 SpeechAI 서버를 쓴다")]
        public bool speechInGame = true;
        [Tooltip("게임 안 듣기(로컬 Whisper)가 안 되는 PC 에서 Gemini 에 소리를 보내 받아쓴다. 켜면 마이크에 잡힌 소리가 구글로 가고 무료 한도도 쓴다 — 기본 끔")]
        public bool speechCloudAsr = false;
        [Tooltip("SpeechAI 폴더(start_server_auto.bat 이 있는 곳). 비우면 프로젝트 옆 SpeechAI → Tools/SpeechAI → ../NaturalLanguage_project/Tools/SpeechAI 순서로 찾는다")]
        public string speechServerDir = "";

        [Header("진단")]
        [Tooltip("Game 창 왼쪽 위에 음성 경로 진단 HUD(마이크→송신→수신→출력)를 크게 그린다. F9 토글. 확인 끝나면 끔")]
        public bool debugHud = true;

        /// <summary>재생 시작까지의 고정 지연 = 네트워크 여유 + 무전 중계 (VOI-403).</summary>
        public int PlaybackDelayMs { get { return networkJitterMs + radioRelayMs; } }
    }
}
