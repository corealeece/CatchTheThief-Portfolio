using System;
using System.Diagnostics;
using Unity.InferenceEngine;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace CTT.Voice
{
    public enum TransmitEndReason { Released, TimeLimit, Disconnected, Shutdown }

    /// <summary>
    /// 음성 서브시스템 진입점 «Facade» (설계 4.4.4, VOI-101, VOI-102).
    /// 세 스레드에 걸친 파이프라인을 조립한다.
    ///   메인      : MicCaptureService → Resampler → Pcm16Encoder → VoiceUdpClient.Send
    ///   네트워크  : VoiceUdpClient.ReceiveLoop → JitterBuffer(화자별 LockFreeRingBuffer)
    ///   오디오    : PlaybackScheduler → RadioToneFilter (+ProceduralSquelch) → 출력
    /// 사람과 봇은 같은 컴포넌트를 쓴다. 차이는 프레임 공급원(마이크 / RadioInjector) 하나뿐이다.
    /// </summary>
    [RequireComponent(typeof(AudioSource))]
    public class VoiceSystem : MonoBehaviour
    {
        const int LocalSpeaker = 0;

        [SerializeField] VoiceConfig config;
        [Tooltip("Start 에서 자동으로 Init(config)")] public bool initOnStart = true;
        [Tooltip("사람 = 마이크 사용 / 봇 = 끄고 RadioInjector 를 공급원으로")] public bool useMicrophone = true;
        [Tooltip("헤드리스 봇은 끈다")] public bool enablePlayback = true;
        [Tooltip("릴레이에 참가할 때 요청할 슬롯 (게임 슬롯과 맞추기). -1 = 릴레이가 정해 주는 대로. 이미 배정된 뒤엔 바꿔도 적용 안 됨")]
        public int wantedSlot = -1;
        [Tooltip("settings.json 의 voice 항목으로 덮어쓰기 (설계 2.6)")] public bool applySettingsJson = true;
        [Tooltip("개발 계측 전용 flags bit2. 배포 빌드에서는 항상 0")] public bool markAsBotForDevMetrics = false;
        [Tooltip("봇의 귀: 받은 무전을 발화 단위(16kHz)로 모아 UtteranceReceived 로 넘긴다. enablePlayback 이 꺼져 있을 때만 동작")]
        public bool collectUtterances = false;

        /// <summary>(말한 슬롯, 16kHz mono PCM) — 누군가 무전 한 마디를 끝낼 때마다 (메인 스레드)</summary>
        public event Action<int, float[]> UtteranceReceived;
        /// <summary>UtteranceReceived 와 같고, 가까이(대면) 말이었는지도 같이 (11/14)</summary>
        public event Action<int, float[], bool> UtteranceHeard;
        UtteranceCollector _collector;

        /// <summary>(보낸 프레임 16kHz, seq, flags) — 실제로 네트워크에 나간 소리(스킨 적용 후). 블라인드 테스트 녹음용</summary>
        public event Action<float[], uint, byte> FrameSent;
        /// <summary>마이크 프레임(16kHz, 변환 전 원음) 그대로 — 학습용 녹음기(VoiceDataRecorder) 등. 메인 스레드</summary>
        public event Action<float[], uint> RawFrameCaptured;
        [Tooltip("-99 이면 슬롯별 기본값(VoiceConfig.skinSemitones), 아니면 이 값(반음)으로 고정")]
        public float skinOverrideSemitones = -99f;
        [Tooltip("이 화자의 음성이 이미 목표 높이로 맞춰져 들어오면 켠다 (봇: 서버가 WORLD 로 미리 맞춤). 켜면 보이스 스킨을 건너뛴다")]
        public bool skipSkin = false;
        VoiceSkin _skin;

        [Header("LLVC 보이스 체인저 (Sentis)")]
        [Tooltip("켜면 보이스 스킨 대신 LLVC 모델로 목소리를 바꿔서 보낸다 (송신 중일 때만 계산)")]
        public bool llvcEnabled = false;
        [Tooltip("목소리 가면 목록 (Assets/Data/Models/VoiceMasks/VoiceMaskLibrary.asset). 여기서 voiceMask 를 찾는다")]
        public VoiceMaskLibrary voiceMaskLibrary;
        [Tooltip("쓸 목소리 id — m1_MBK m1_YTJ m2_JGS m2_CJH m3_LSK m3_CJH f1_YHI f1_HMJ f2_LJH f2_JHL f3_YJE f3_HDM (가면 이름 female1 등도 가능)")]
        public string voiceMask = "f1_YHI";
        [Tooltip("voiceMask 를 못 찾을 때 쓰는 모델 (직접 지정)")]
        public ModelAsset llvcModel;
        public enum LlvcPitchMode { Auto, Manual, Off }
        [Tooltip("VoiceMasks 모델은 음높이를 학습하지 않았다 → 넣기 전에 피치 이동이 필요.\n" +
                 "Auto: 반음 = round(12·log2(목표 음높이 / 내 중앙 음높이)), ±14 제한 (팀원 README 규칙). 내 음높이는 말하는 동안 계속 측정\n" +
                 "Manual: 아래 반음 값으로 고정\nOff: 이동 없음")]
        public LlvcPitchMode llvcPitchMode = LlvcPitchMode.Auto;
        [Range(-14f, 14f)] [Tooltip("Manual 일 때 반음 (+12 = 한 옥타브 위). 남→여 보통 +8~+12")]
        public float llvcManualSemitones = 0f;
        [Tooltip("목표 음높이 Hz — voiceMask 를 찾으면 자동으로 채워짐. 0 이면 Auto 이동 안 함")]
        public float llvcTargetF0 = 0f;
        [Tooltip("Auto 에서 내 음높이를 아직 못 쟀을 때 쓰는 값 (Hz). 남자 약 120, 여자 약 210")]
        public float llvcUserF0Guess = 120f;
        VoiceSkin _llvcPitch;
        PitchTracker _llvcTracker;
        public enum LlvcPitchShifter { Psola, DelayLine, TeamYin }
        [Tooltip("피치 이동 방식. Psola = 주기 단위로 잘라 붙임(배음 깨끗, 기계음 적음, 지연 +37ms) / DelayLine = 예전 방식(20ms 창, 크게 올리면 웅웅거림) / TeamYin = 팀원 학습 때 쓴 VoicePitchShifter 그대로(지연 10ms)")]
        public LlvcPitchShifter llvcPitchShifter = LlvcPitchShifter.Psola;
        PsolaShifter _psola;
        VoicePitchShifter _teamPs;
        [Tooltip("LLVC 출력의 1kHz 배수(1~7kHz) 기계음을 깎는 빗살 노치 필터 (김동규 FrameBuzzFilter). 지연 없음")]
        public bool llvcBuzzFilter = true;
        readonly FrameBuzzFilter _buzz = new FrameBuzzFilter();
        int _pitchDelay;

        [Header("말 사이 잡음 막기 (게이트)")]
        [Tooltip("LLVC 는 말하지 않을 때의 마이크 잡음도 목소리로 바꾸려다 '지지직' 소리를 만든다.\n" +
                 "켜면 원음이 바닥 잡음보다 llvcGateDb 이상 클 때만 변환된 소리를 내보내고, 쉴 때는 무음으로 만든다")]
        public bool llvcGate = true;
        [Range(3f, 20f)] [Tooltip("바닥 잡음보다 몇 dB 커야 '말'로 볼지. 잡음이 계속 새면 올리고, 말 끝이 잘리면 내린다")]
        public float llvcGateDb = 10f;
        [Tooltip("말소리가 끊긴 뒤에도 이만큼은 열어둔다 (ms) — 말끝 잘림 방지")]
        public int llvcGateHoldMs = 240;
        [Tooltip("게이트를 이만큼 미리 연다 (ms). 모음 앞의 약한 자음(ㅅ,ㅎ,ㄱ…)이 잘려 발음이 뭉개지는 것 방지. 변환 지연보다 작아야 함")]
        [Range(0, 70)] public int llvcGateLookaheadMs = 60;
        [Tooltip("숨소리 거르기: 소리가 커도 '목소리(음높이가 있는 소리)'가 섞여 있을 때만 게이트를 연다.\n" +
                 "숨소리·바람·키보드는 음높이가 없어서 걸러짐. 자음(ㅅ,ㅎ)은 앞뒤 모음 덕분에 hold/미리 열기로 살아남음")]
        public bool gateNeedsVoice = true;
        [Tooltip("Seed-VC(GPU) 일 때 게이트를 미리 여는 시간 (ms). 변환 지연이 커서 길게 잡을 수 있음 → 말 첫 자음(ㅅ,ㅊ)이 안 잘림")]
        [Range(0, 300)] public int remoteGateLookaheadMs = 160;
        SpeechDetector _detector;
        [Tooltip("11/28: 변환된 소리 게이트를 말이 멈춘 뒤 이만큼 더 열어 둔다 (ms). 낱말 사이 쉼에 소리가 뚝뚝 끊기지 않게. 봇 귀에 넘기는 판단은 llvcGateHoldMs 그대로")]
        public int gateReleaseMs = 600;
        int _audioHold;
        [Tooltip("켜면 말하지 않을 때도 변환을 계속 돌린다 → 말 시작마다 모델이 처음부터 다시 시작하지 않아 첫 음절이 안 뭉개지고, 송신 시작 전 자음도 지연(약 80ms) 덕분에 같이 나간다. CPU 는 계속 약 15% 사용")]
        public bool llvcAlwaysRun = true;
        [Header("모델 없이 (비교용)")]
        [Tooltip("켜면 LLVC 모델을 건너뛰고 내 목소리를 피치(PSOLA) + 음색(포먼트)만 올려서 보낸다. 발음은 100% 그대로, 대신 '내 목소리를 높인' 느낌. 플레이 중 바꿔도 됨")]
        public bool voiceDspOnly = false;
        [Range(1f, 1.3f)] [Tooltip("모델 없이 모드의 음색 배율 (1.15~1.2 = 여성 쪽)")] public float voiceDspFormant = 1.18f;
        [Header("보내는 소리 크기")]
        [Range(0.5f, 4f)] [Tooltip("변환을 마친 소리에 곱하는 크기 (봇은 BotVoice.botVoiceGain 으로 정한다). 0.8 을 넘는 부분은 부드럽게 눌러서 찢어지지 않게 한다")]
        public float outputGain = 1f;
        [Tooltip("11/30: 사람 목소리 크기 자동 맞춤 — 변환을 마친 말소리 크기(프레임 RMS 의 위쪽)를 이 값까지 끌어올린다 (0 = 끔). 봇 목소리만큼 크게 들리게. 줄이지는 않는다")]
        public float autoLevelRms = 0f;
        [Tooltip("자동 맞춤이 키울 수 있는 최대 배수")]
        public float autoLevelMaxGain = 6f;
        float _autoLvl, _autoGain = 1f;
        /// <summary>자동 맞춤이 지금 곱하고 있는 배수 / 재고 있는 말소리 크기 (진단용)</summary>
        public float AutoGain { get { return _autoGain; } }
        public float AutoLevel { get { return _autoLvl; } }
        public enum VcEngine { Auto, SeedVcServer, Llvc }
        [Header("변환 엔진 (자동 선택)")]
        [Tooltip("Auto: GPU 변환 서버(seed-vc 폴더의 vc_server.py)가 켜져 있으면 그걸 쓰고, 없거나 멈추면 LLVC(CPU)로 자동 전환")]
        public VcEngine vcEngine = VcEngine.Auto;
        public int seedVcPort = 27870;
        [Range(2, 30)] [Tooltip("서버 블록 외에 더 기다리는 프레임(20ms 단위). 끊기면 늘리고, 지연이 크면 줄인다")] public int seedVcExtraFrames = 10;
        /// <summary>지금 실제로 쓰는 변환 엔진 (HUD 표시용)</summary>
        public string ActiveEngine { get; private set; } = "";
        public RemoteVcStreamer Remote => _remote;
        RemoteVcStreamer _remote;
        bool _remoteWasOn;
        bool _remoteResetDone;
        float _gateFloor = 0.003f, _gateEnv;
        int _gateHold, _gateW;
        float[] _gateQ;
        /// <summary>지금 원음이 '말'로 판단되는가 (게이트 열림)</summary>
        public bool LlvcGateOpen { get; private set; }
        /// <summary>추적 중인 마이크 바닥 잡음 (RMS)</summary>
        public float MicNoiseFloor => _gateFloor;

        [Header("디버그 녹음 (지지직 원인 찾기용)")]
        [Tooltip("켜면 한 마디 끝날 때마다 Logs/llvc_debug 에 원음(_in) / 변환해서 보낸 소리(_sent) / 내 스피커로 실제 재생된 소리(_play) wav 를 저장")]
        public bool llvcDebugRecord = false;
        readonly float[] _dbgIn = new float[16000 * 30], _dbgSent = new float[16000 * 30];
        int _dbgN;
        float[] _dbgPlay;
        volatile int _dbgPlayN;
        volatile bool _dbgPlayOn;
        int _dbgPlayCh = 1;
        double _dbgSaveAt = -1;
        long _dbgUnderrunStart;
        // 김동규 요청: 리샘플 전 마이크 원본(48k) + 피치 이동 후 모델 입력(16k)
        readonly float[] _dbgModel = new float[16000 * 30];
        float[] _dbgRaw;
        int _dbgRawN, _dbgRawRate = 48000;
        readonly float[] _rawPre = new float[8192];
        int _rawPrePos;
        /// <summary>지금 쓰는 목소리 id (없으면 빈 문자열)</summary>
        public string ActiveVoiceMask { get; private set; } = "";
        /// <summary>마이크에서 추정한 내 평균 음높이 (Hz, Auto 모드에서만)</summary>
        public float LlvcInputF0 => _beatriceOn && _beatrice != null ? _beatrice.UserF0 : _llvcTracker != null ? _llvcTracker.MedianF0 : 0f;
        /// <summary>지금 적용 중인 피치 이동 (반음)</summary>
        public float LlvcShiftSemitones => _beatriceOn && _beatrice != null ? _beatrice.Semitones : llvcPitchMode == LlvcPitchMode.Off ? 0f
            : llvcPitchShifter == LlvcPitchShifter.Psola ? (_psola != null ? _psola.Semitones : 0f)
            : llvcPitchShifter == LlvcPitchShifter.TeamYin ? (_teamPs != null ? _teamPs.Semitones : 0f) : (_llvcPitch != null ? _llvcPitch.Semitones : 0f);

        public enum VoiceGender { Female, Male }
        [Header("목소리 (여자/남자 버튼)")]
        public VoiceGender voiceGender = VoiceGender.Female;
        [Tooltip("CPU(LLVC) 일 때 여자 목소리 가면")] public string femaleMask = "f1_YHI";
        [Tooltip("CPU(LLVC) 일 때 남자 목소리 가면")] public string maleMask = "m1_MBK";

        /// <summary>여자/남자 목소리 바꾸기 — GPU(Seed-VC)는 서버의 참고 목소리를, CPU(LLVC)는 가면 모델을 바꾼다</summary>
        public void SetGender(VoiceGender g)
        {
            voiceGender = g;
            if (_remote != null) _remote.Voice = (int)g;
            string m = g == VoiceGender.Male ? maleMask : femaleMask;
            if (voiceMask != m) SetVoiceMask(m);
            Debug.Log($"[Voice] 목소리 → {(g == VoiceGender.Male ? "남자" : "여자")} (CPU 가면 {m})");
        }

        /// <summary>목소리 교체 (플레이 중에도 가능). 다음 프레임에 새 모델을 불러온다</summary>
        public void SetVoiceMask(string id)
        {
            voiceMask = id;
            _llvc?.Dispose();
            _llvc = null;
        }
        [Tooltip("CPU 권장: 학교 PC 처럼 GPU 가 약해도 돌고, 작은 모델이라 GPU 보다 빠름")]
        public BackendType llvcBackend = BackendType.CPU;
        LlvcStreamer _llvc;

        [Header("Beatrice 보이스 체인저 (가면 목소리 — 게임 시작 때 슬롯마다 무작위 배정)")]
        [Tooltip("Beatrice 목소리 목록 (Assets/Data/Voice/Models/Beatrice/BeatriceVoiceLibrary.asset)")]
        public BeatriceVoiceLibrary beatriceLibrary;
        [Tooltip("쓸 Beatrice 목소리 id (예: f1_YHI). 목록에 있으면 LLVC·Seed-VC 대신 이 목소리로 바꿔서 보낸다. 비우면 예전 방식")]
        public string beatriceVoice = "";
        [Tooltip("출력 대기 시간 (ms). 블록 20ms + 계산 시간 + 화면 프레임 간격을 덮어야 한다. 소리가 끊기면(HUD 의 '끊김'이 계속 늘면) 늘린다")]
        [Range(40, 300)] public int beatriceLatencyMs = 70;
        [Tooltip("자동 반음 수에 더할 값 (목소리를 조금 더 높게/낮게)")]
        public float beatriceExtraSemitones = 0f;
        [Tooltip("마이크로 잰 내 음높이를 저장해 두고 다음 판에 바로 쓴다 (사람만). 다른 사람이 이 PC 를 쓰면 말하는 동안 다시 맞춰진다")]
        public bool beatriceRememberUserF0 = true;
        const string UserF0Key = "voice.beatrice.userF0.v2";
        // 5초 창 안에서 버린 입력이 소리 길이로 이만큼(ms) 넘으면 실시간이 안 되는 PC 로 본다.
        // 11/26 병합: 팀원 새 모델은 블록이 20ms(예전 40ms) → 블록 개수 대신 시간으로 센다 (어느 모델이든 같은 기준)
        const int BeatriceGiveUpMs = 2400;
        // 11/25 v3: 판 시작 때 모델·씬을 불러오느라 잠깐 밀린 것까지 세서, 빠른 PC 도 Beatrice 를 포기하고 무거운 LLVC(메인 스레드)로 가던 문제
        //   → 처음 8초는 세지 않고, 그 뒤로는 5초 창 안에서 계속 밀릴 때만 포기한다. 포기하면 LLVC 대신 가벼운 변조(DSP)로 간다
        //   (Beatrice 를 작업 스레드에서도 못 돌리는 PC 는 LLVC 를 메인 스레드에서 돌리면 게임이 버벅이고 목소리도 끊긴다)
        const int BeatriceWarmupFrames = 400, BeatriceWindowFrames = 250;   // 20ms 프레임 단위 (8초 / 5초)
        int _beaFrames, _beaDropMark;
        [Tooltip("LLVC 한 번 계산이 조각 길이의 이 비율보다 오래 걸리면 이 PC 는 느린 것으로 보고 가벼운 변조(DSP)로 바꾼다")]
        public float llvcSlowRatio = 0.7f;
        BeatriceStreamer _beatrice;
        bool _beatriceOn, _beatriceWarned;
        public BeatriceStreamer Beatrice => _beatrice;

        /// <summary>Beatrice 목소리 교체 (플레이 중에도 가능). 다음 프레임에 새 모델을 불러온다. 빈 문자열이면 예전 방식(LLVC·Seed-VC)으로</summary>
        public void SetBeatriceVoice(string id)
        {
            id = id ?? "";
            if (beatriceVoice == id && (_beatrice == null || _beatrice.VoiceId == id)) return;
            beatriceVoice = id;
            DisposeBeatrice();
            _beatriceWarned = false;
        }

        bool _wentLight;   // 이번 판에 Beatrice 를 포기하고 가벼운 변조로 넘어갔나 (GoLight)

        /// <summary>
        /// Beatrice 를 처음부터 다시 시도한다 (F1 개발자 메뉴에서 목소리·출력 대기를 직접 바꿨을 때, 11/27).
        /// 이번 판에 "실시간을 못 따라감"으로 가벼운 변조에 넘어가 있었다면 그것도 풀고 고른 모델부터 다시 불러 본다 — 또 못 따라가면 다시 가벼운 변조로 간다.
        /// (예전에는 한 번 넘어가면 목소리를 바꿔도 그 판 내내 가벼운 변조였다)
        /// </summary>
        public void RetryBeatrice()
        {
            DisposeBeatrice();
            _beatriceWarned = false;
            if (_wentLight)
            {
                _wentLight = false;
                voiceDspOnly = false;
                ActiveEngine = "";
                Debug.Log("[Voice] 가벼운 변조 해제 — Beatrice 를 다시 시도합니다");
            }
        }

        void DisposeBeatrice()
        {
            if (_beatrice == null) return;
            if (useMicrophone && beatriceRememberUserF0 && _beatrice.Calibrated)
                PlayerPrefs.SetFloat(UserF0Key, _beatrice.UserF0);
            _beatrice.Dispose();
            _beatrice = null;
        }

        /// <summary>이번 프레임을 Beatrice 로 바꾸는가. 필요하면 모델을 불러온다</summary>
        bool EnsureBeatrice()
        {
            if (!llvcEnabled || voiceDspOnly || beatriceLibrary == null || string.IsNullOrEmpty(beatriceVoice)) return false;
            if (_beatrice != null) return true;
            if (_beatriceWarned) return false;
            var e = beatriceLibrary.Find(beatriceVoice);
            if (e == null)
            {
                Debug.LogWarning($"[Voice] Beatrice 목소리 '{beatriceVoice}' 를 목록에서 못 찾음 — 예전 방식(LLVC·Seed-VC)으로 보냅니다");
                _beatriceWarned = true;
                return false;
            }
            try
            {
                float known = useMicrophone && beatriceRememberUserF0 ? PlayerPrefs.GetFloat(UserF0Key, 0f) : 0f;
                _beatrice = new BeatriceStreamer(e.id, e.model.bytes, e.config.text, Config.FrameSamples, known, llvcUserF0Guess,
                                                 beatriceLatencyMs, beatriceExtraSemitones);
            }
            catch (Exception ex)
            {
                Debug.LogError($"[Voice] Beatrice 목소리 '{beatriceVoice}' 불러오기 실패 — 예전 방식으로 보냅니다: {ex.Message}");
                _beatriceWarned = true;
                return false;
            }
            _beaFrames = 0; _beaDropMark = 0;
            Debug.Log($"[Voice] Beatrice 준비 — 목소리 {e.id}, 목표 음높이 {_beatrice.TargetF0:0}Hz, 블록 {_beatrice.BlockMs}ms, " +
                      $"지연 {_beatrice.TotalLatencySamples * 1000 / Config.sampleRate}ms, 시작 반음 {_beatrice.Semitones:+0.0;-0.0;0} (내 음높이 {_beatrice.UserF0:0}Hz{(_beatrice.Calibrated ? "" : " 추정")})");
            return true;
        }

        /// <summary>
        /// 가벼운 변조로 바꾼다 (11/25 v3): 모델 없이 음높이(PSOLA)와 음색(포먼트)만 목표 목소리 쪽으로. 계산이 거의 없어서 어떤 PC 에서도 끊기지 않는다.
        /// targetF0 = 배정된 가면 목소리의 목표 음높이 (여자 목소리면 높게·음색 밝게, 남자면 낮게·어둡게) — 가면 성별은 그대로 유지된다.
        /// </summary>
        void GoLight(string why, float targetF0)
        {
            if (voiceDspOnly) return;
            voiceDspOnly = true;
            _wentLight = true;
            if (targetF0 > 0f) llvcTargetF0 = targetF0;
            if (llvcTargetF0 <= 0f) llvcTargetF0 = voiceGender == VoiceGender.Male ? 110f : 220f;   // 음높이까지 학습한 LLVC 모델은 목표가 0 → 가면 성별로
            if (llvcPitchMode == LlvcPitchMode.Off) llvcPitchMode = LlvcPitchMode.Auto;
            llvcPitchShifter = LlvcPitchShifter.Psola;
            voiceDspFormant = llvcTargetF0 >= 165f ? 1.16f : 0.9f;
            if (_llvc != null) { _llvc.Dispose(); _llvc = null; }
            ActiveEngine = "가벼운 변조 (DSP)";
            Debug.LogWarning($"[Voice] {why} — 이 PC 는 이번 판 가벼운 변조(음높이·음색만)로 보냅니다. 목표 {llvcTargetF0:0}Hz, 음색 x{voiceDspFormant:0.00}");
        }

        /// <summary>가면(Beatrice) 모델을 지금 불러 둔다 — 봇은 첫 말을 하기 전에 (불러오는 동안은 무음이라 첫 마디 앞이 빠졌다)</summary>
        public void PrewarmChanger() { if (Initialized) EnsureBeatrice(); }

        /// <summary>변환 엔진 표시를 Beatrice 로 (GPU 서버 쪽 상태는 끈다)</summary>
        void UseBeatriceEngine()
        {
            const string name = "Beatrice (CPU)";
            if (ActiveEngine != name)
            {
                Debug.Log(ActiveEngine != "" ? $"[Voice] 변환 엔진 전환: {ActiveEngine} → {name}" : $"[Voice] 변환 엔진: {name}");
                ActiveEngine = name;
            }
            ActiveVoiceMask = _beatrice.VoiceId;
            _remoteWasOn = false;
            _pitchDelay = 0;
        }

        [Header("상시 음성 채팅 (V 키 없이)")]
        [Tooltip("켜면 말하는 순간 자동 송신, 조용해지면 자동 종료. 쿨다운·1회 제한 없음, 무전 연출 지연(radioRelayMs)=0")]
        public bool openMic = true;
        [Tooltip("이만큼 조용하면 한 마디가 끝난 것으로 보고 송신을 닫는다 (ms). 봇은 이 단위로 말을 알아듣는다")]
        public int openMicSilenceMs = 700;
        uint _openMicLastVoiced;

        [Header("대면(가까이) 음성 — V 키 = 무전, 그냥 말하기 = 가까이 (11/14)")]
        [Tooltip("켜면 V 를 안 누르고 말할 때 자동으로 '가까이' 송신 (FlagProximity). 무전 규칙(쿨다운·8초)은 무전에만, 가까이는 제한 없음")]
        public bool proximityOpenMic = false;
        [Tooltip("스피커로 다른 사람 목소리가 나오는 동안(+여유)은 가까이 송신을 새로 열지 않는다 — 스피커 소리가 마이크로 들어가 되울리지 않게. 헤드셋이면 꺼도 됨")]
        public bool proximityHalfDuplex = false;   // 11/28: 기본 끔 (게임 VoiceConfig 가 덮어씀)
        public float proximityEchoTailSec = 0.4f;
        [Tooltip("11/28: 스피커로 나간 목소리가 마이크에 정말 들어오는지 재서, 안 들어오면(헤드셋) 위의 막기를 풀어 디스코드처럼 서로 겹쳐 말해도 다 나가게 한다.\n" +
                 "스피커를 쓰면 마이크에 봇·팀원 소리가 잡히므로 예전처럼 막는다 (봇이 자기 말을 다시 듣고 대답하는 것 방지)")]
        public bool halfDuplexAutoHeadset = true;
        float _echoPlayMean = -1f, _echoQuietMean = -1f;
        int _echoPlayFrames;
        bool _headsetLikely;
        /// <summary>스피커 소리가 마이크에 안 잡힘(헤드셋으로 보임) — 이때는 반이중으로 막지 않는다</summary>
        public bool HeadsetLikely => _headsetLikely;

        /// <summary>
        /// 스피커 소리가 마이크로 들어오는 정도를 잰다 (내가 송신 중이 아닌 프레임만): 누군가의 목소리가 크게 나가는 동안의 마이크 크기 ÷ 아무 소리도 안 나갈 때의 마이크 크기.
        /// 헤드셋이면 둘이 거의 같고(1배 안팎), 스피커면 봇·팀원 목소리가 마이크에 잡혀 몇 배로 커진다
        /// </summary>
        void TrackEchoPickup(float rawRms)
        {
            if (_playback == null || IsTransmitting || InputMuted) return;
            float p = _playback.RecentOutputLevel;
            if (p >= 0.03f)
            {
                _echoPlayMean = _echoPlayMean < 0f ? rawRms : _echoPlayMean + (rawRms - _echoPlayMean) * 0.01f;
                _echoPlayFrames++;
            }
            else if (p < 0.002f && !_playback.RecentlyAudible(0.5))
                _echoQuietMean = _echoQuietMean < 0f ? rawRms : _echoQuietMean + (rawRms - _echoQuietMean) * 0.01f;
            if (_echoPlayFrames < 150 || _echoQuietMean <= 0f) return;   // 목소리가 나가는 동안 3초 이상 재고 나서 판단
            float ratio = _echoPlayMean / Math.Max(_echoQuietMean, 0.0005f);
            if (!_headsetLikely && ratio < 1.3f)   // 되울림이 바닥 잡음 수준 = 게이트(10dB)를 못 넘는다
            {
                _headsetLikely = true;
                Debug.Log($"[Voice] 스피커 소리가 마이크에 안 잡힘 (x{ratio:0.0}) — 헤드셋으로 보고 남이 말하는 중에도 가까이 말을 막지 않습니다");
            }
            else if (_headsetLikely && ratio > 2.0f)
            {
                _headsetLikely = false;
                Debug.Log($"[Voice] 스피커 소리가 마이크에 잡힘 (x{ratio:0.0}) — 남이 말하는 동안은 가까이 말을 새로 열지 않습니다 (되울림 방지)");
            }
        }
        /// <summary>게임이 잠시 가까이 송신을 막을 때 (메뉴 등)</summary>
        public bool ProximityMuted { get; set; }
        bool _txProximity;
        double _proxBlockedUntil;
        /// <summary>지금 송신이 가까이 말인가 (송신 중일 때만 true)</summary>
        public bool TransmitIsProximity => IsTransmitting && _txProximity;
        /// <summary>마지막(또는 지금) 송신이 가까이 말이었나 — 송신이 끝난 직후에도 유지</summary>
        public bool LastTransmitProximity => _txProximity;
        public LlvcStreamer Llvc => _llvc;
        public float CurrentSkinSemitones => _skin != null ? _skin.Semitones : 0f;

        public VoiceConfig Config { get; private set; }
        public MicCaptureService Mic { get; private set; }
        public VoiceChannelPolicy Policy { get; private set; }
        public QuickChatService QuickChat { get; private set; }
        public VoiceMetrics Metrics { get; private set; }

        public bool Initialized { get; private set; }
        public bool IsTransmitting { get; private set; }
        /// <summary>true 인 동안 마이크 입력을 무음으로 (DelayedVoiceMonitor 가 재생 중에 켬). 바닥 잡음 추적도 멈춤</summary>
        public bool InputMuted { get; set; }
        long _missAtBegin; double _txBeganAt;
        public bool Connected => _slot != null && _slot.IsAssigned;
        public bool RelayFull => _slot != null && _slot.RelayFull;
        public byte Slot => _slot != null ? _slot.Slot : VoicePacket.SlotUnassigned;
        public int ConfiguredDelayMs => Config != null ? Config.TotalDelayMs : 0;
        public float LastRms { get; private set; }
        /// <summary>지금 쓰고 있는 발화 감지 임계값 (적응형이면 바닥 레벨 기반)</summary>
        public float EffectiveThreshold { get; private set; }
        /// <summary>직전 프레임이 목소리로 판정됐는가</summary>
        public bool IsVoiced { get; private set; }
        float _noiseFloor = 0.003f;
        float[][] _preRoll;
        uint[] _preRollSeq;
        uint _lastSentCounter;

        public DenyReason LastDeny { get; private set; }
        public float LastDenyRemain { get; private set; }
        public double LastDenyAt { get; private set; } = -999;
        public TransmitEndReason LastEndReason { get; private set; }
        public float LastRoundTripMs { get; private set; } = -1;

        /// <summary>true = 송신 시작, false = 송신 종료 (LastEndReason 참고)</summary>
        public event Action<bool> TransmitStateChanged;

        public static double Now => (double)Stopwatch.GetTimestamp() / Stopwatch.Frequency;

        VoiceUdpClient _udp;
        RelaySlotClient _slot;
        JitterBuffer _jitter;
        PlaybackScheduler _playback;
        IVoiceFrameSource _source;
        VoiceFrameSink _onFrame;
        LatencyLog _latencyLog;

        readonly byte[] _pkt = new byte[VoicePacket.Size];
        readonly byte[] _aux = new byte[VoicePacket.AuxSize];
        float[] _silence;
        readonly long[] _sendTicks = new long[4096];
        bool _sendStartFlag;
        uint _hangUntil, _lastCounter;
        ushort _tx;
        double _nextWatchdog, _nextMetrics;
        volatile bool _playbackReady;

        void Start()
        {
            if (initOnStart && config != null && !Initialized) Init(config);
        }

        public void Init(VoiceConfig cfg)
        {
            if (Initialized) return;
            Config = Instantiate(cfg);
            if (applySettingsJson) VoiceSettingsFile.ApplyTo(Config);
            if (!useMicrophone) openMic = false;  // 봇은 자기 로직(BotListenTester)으로 송신한다
            if (openMic) Config.radioRelayMs = 0; // 실시간 대화: 무전 연출 지연 없음 (네트워크 지터 버퍼만)

            int outRate = AudioSettings.outputSampleRate;
            Metrics = new VoiceMetrics(outRate);
            Policy = new VoiceChannelPolicy(Config.cooldownSec, Config.maxTransmitSec, Config.quickChatMinGapSec);
            _jitter = new JitterBuffer(Config.FrameSamples, Metrics);
            _silence = new float[Config.FrameSamples];
            int preRollFrames = Math.Max(1, Config.vadPreRollMs / Config.frameMs + 1); // +1 = 현재 프레임 칸
            _preRoll = new float[preRollFrames][];
            for (int i = 0; i < preRollFrames; i++) _preRoll[i] = new float[Config.FrameSamples];
            _preRollSeq = new uint[preRollFrames];
            _onFrame = OnFrame;

            _udp = new VoiceUdpClient();
            _slot = new RelaySlotClient(_udp, Config.slotRetryMs, Config.keepAliveMs) { WantedSlot = wantedSlot };
            QuickChat = new QuickChatService(Config.quickChatPresets, Policy,
                id => { VoicePacket.WriteAux(_aux, VoicePacket.MagicQuickChat, Slot, id, 0); _udp.Send(_aux, _aux.Length); });

            _udp.OnVoice = (buf, n) => _jitter.Push(buf, Stopwatch.GetTimestamp());
            _udp.OnAux = buf =>
            {
                if (buf[0] == VoicePacket.MagicQuickChat) QuickChat.EnqueueFromNetwork(buf[1], buf[2]);
                else _slot.HandleAux(buf);
            };
            if (tunnelSend != null) _udp.StartTunnel(tunnelSend);   // 참가자 PC: 호스트의 릴레이까지 게임 연결을 타고 간다
            else _udp.Start(Config.relayHost, VoiceRelayHost.ActivePort > 0 ? VoiceRelayHost.ActivePort : Config.relayPort); // 에디터에서 포트가 바뀌었으면 그쪽으로

            if (useMicrophone)
            {
                Mic = new MicCaptureService(Config, Metrics);
                Mic.RawTap = OnRawMic;
                Mic.Select(Config.micDevice);
                if (_source == null) _source = Mic;
            }

            if (enablePlayback)
            {
                _playback = new PlaybackScheduler(_jitter, Metrics, Config, outRate);
                var src = GetComponent<AudioSource>();
                // OnAudioFilterRead 가 불리려면 AudioSource 가 재생 중이어야 한다 → 무음 루프
                src.clip = AudioClip.Create("voice-bus", outRate, 1, outRate, false);
                src.loop = true;
                src.playOnAwake = false;
                src.spatialBlend = 0f; // 무전은 거리와 무관 (대면 육성 없음, VOI-104)
                src.Play();
                _playbackReady = true;
            }
            if (collectUtterances)
            {
                if (enablePlayback) Debug.LogWarning("[Voice] collectUtterances 는 enablePlayback 이 꺼진 봇에서만 동작합니다");
                else _collector = new UtteranceCollector(_jitter, Config.FrameSamples, Config.sampleRate);
            }
            if (Config.writeLatencyCsv) _latencyLog = new LatencyLog();

            Initialized = true;
            Debug.Log($"[Voice] Init — relay {Config.relayHost}:{Config.relayPort}, 지연 {Config.networkJitterMs}+{Config.radioRelayMs}={Config.TotalDelayMs}ms, " +
                      $"mic={(useMicrophone ? "on" : "off")}, playback={(enablePlayback ? "on" : "off")}");
        }

        /// <summary>릴레이 참가 전에 원하는 슬롯을 바꾼다 (게임 슬롯이 정해졌을 때). 이미 배정됐으면 무시.</summary>
        /// <summary>Init 전에 넣으면 UDP 대신 이 함수로 패킷을 보낸다 (참가자 PC → 게임 연결 → 호스트 릴레이). 받은 패킷은 TunnelReceive 로</summary>
        public Action<byte[], int> tunnelSend;
        public void TunnelReceive(byte[] buf, int n) { if (_udp != null) _udp.Inject(buf, n); }

        public void SetWantedSlot(int slot)
        {
            wantedSlot = slot;
            if (_slot != null && !_slot.IsAssigned) _slot.WantedSlot = slot;
        }

        /// <summary>프레임 공급원 교체. null 이면 마이크. 봇은 RadioInjector 를 넣는다.</summary>
        public void SetFrameSource(IVoiceFrameSource source) => _source = source ?? Mic;

        // ───────────── 송신 (VOI-101, PTT) ─────────────

        public bool BeginTransmit() => BeginTransmit(false);

        /// <summary>proximity = 가까이(대면) 말: 무전 규칙 없이, 받는 쪽에서 거리·방향 크기로. 다른 채널로 송신 중이면 그걸 닫고 바꾼다</summary>
        public bool BeginTransmit(bool proximity)
        {
            if (!Initialized) return Deny(DenyReason.NotInitialized, 0);
            if (IsTransmitting)
            {
                if (_txProximity == proximity) return true;
                if (!proximity && !Connected) return Deny(DenyReason.NotConnected, 0);
                EndTransmit(TransmitEndReason.Released);   // 가까이 말하다 V 누름 → 무전으로 (또는 반대)
            }
            if (!Connected) return Deny(DenyReason.NotConnected, 0);
            double now = Now;
            if (!openMic && !proximity)
            {
                if (!Policy.CanTransmit(LocalSpeaker, now, out var reason, out float remain)) return Deny(reason, remain);
                Policy.OnTransmitBegin(LocalSpeaker, now);
            }
            _txProximity = proximity;
            IsTransmitting = true;
            if (_remote != null) { _missAtBegin = _remote.Missing; _txBeganAt = Now; }
            _sendStartFlag = true;
            _hangUntil = _lastCounter;
            if (!llvcAlwaysRun) // 계속 돌리는 모드에선 초기화하지 않는다 (초기화하면 첫 음절이 뭉개짐)
            {
                _llvc?.Reset(); // 이전 말의 꼬리가 섞이지 않게
                if (_gateQ != null) Array.Clear(_gateQ, 0, _gateQ.Length);
                _psola?.Reset(); // 지난 말의 꼬리가 섞이지 않게
                _buzz.Reset();
                _gateEnv = 0f;
            }
            if (llvcDebugRecord)
            {
                if (_dbgSaveAt > 0) DebugSave(); // 이전 것 먼저 저장
                _dbgN = 0; _dbgPlayN = 0;
                _dbgRawRate = Mic != null && Mic.DeviceRate > 0 ? Mic.DeviceRate : 48000;
                if (_dbgRaw == null || _dbgRaw.Length < _dbgRawRate * 30) _dbgRaw = new float[_dbgRawRate * 30];
                // 이번 송신을 연 프레임(20ms)은 이미 지나갔으므로 직전 원본을 조금 앞에 붙여 시작을 맞춘다
                int pre = Math.Min(_rawPre.Length, _dbgRawRate * Config.frameMs / 1000 + _dbgRawRate / 400);
                for (int i = 0; i < pre; i++) _dbgRaw[i] = _rawPre[(_rawPrePos - pre + i + _rawPre.Length) % _rawPre.Length];
                _dbgRawN = pre;
                if (_dbgPlay == null) _dbgPlay = new float[AudioSettings.outputSampleRate * 32];
                _dbgUnderrunStart = (long)Metrics.Last.underrunMsTotal;
                _dbgPlayOn = true;
            }
            TransmitStateChanged?.Invoke(true);
            return true;
        }

        public void EndTransmit() => EndTransmit(TransmitEndReason.Released);

        void EndTransmit(TransmitEndReason why)
        {
            if (!IsTransmitting) return;
            IsTransmitting = false;
            if (_remoteWasOn && _remote != null)   // Seed-VC 끊김 진단: 이번 발화 동안 서버에서 못 받은(제때 안 온) 프레임
            {
                long miss = _remote.Missing - _missAtBegin;
                Debug.Log($"[SeedVC] 발화 {Now - _txBeganAt:0.0}초: 못 받은 프레임 {miss}개({miss * 20}ms), 기다리는 시간 {_remote.DelayFrames * 20}ms, " +
                          $"최근 도착 지연 {_remote.LastLagFrames * 20}ms, 서버 평균 {_remote.ServerInferMs}ms/블록 {_remote.BlockFrames * 20}ms");
            }
            if (llvcDebugRecord) _dbgSaveAt = Now + Math.Max(0.3, Config.TotalDelayMs / 1000.0 + 0.3); // 재생 꼬리까지 받고 저장
            LastEndReason = why;
            if (!openMic && !_txProximity)
            {
                Policy.OnTransmitEnd(LocalSpeaker, Now); // 쿨다운 15초 시작 (VOI-106)
                _proxBlockedUntil = Now + Config.TotalDelayMs / 1000.0 + 0.1;   // 무전 꼬리가 다 나가기 전에 가까이 말이 시작돼 끊기지 않게
            }

            // 끝 패킷: 무음 프레임에 bit1. 시작 패킷을 아직 못 보냈으면(아주 짧은 탭) 보낼 것이 없다.
            if (Connected && !_sendStartFlag)
                SendFrame(_silence, _lastCounter + 1, VoicePacket.FlagEnd);
            _sendStartFlag = false;
            TransmitStateChanged?.Invoke(false);
        }

        public bool SendQuickChat(byte id)
        {
            if (!Initialized) return Deny(DenyReason.NotInitialized, 0);
            if (!Connected) return Deny(DenyReason.NotConnected, 0);
            if (!QuickChat.Send(id, LocalSpeaker, Slot, Now, out float remain)) return Deny(DenyReason.QuickChatTooFast, remain);
            return true;
        }

        bool Deny(DenyReason reason, float remain)
        {
            LastDeny = reason;
            LastDenyRemain = remain;
            LastDenyAt = Now;
            return false;
        }

        public float TransmitRemaining => Policy != null ? Policy.TransmitRemaining(LocalSpeaker, Now) : 0f;
        public float CooldownRemaining => Policy != null ? Policy.CooldownRemaining(LocalSpeaker, Now) : 0f;
        public bool IsSpeakerActive(int slot) => _playback != null && _playback.IsSpeaking(slot);
        /// <summary>이 슬롯의 소리를 재생하지 않는다 (같은 편 무전만 듣기 등)</summary>
        public void SetSpeakerMuted(int slot, bool muted) { _playback?.SetMuted(slot, muted); }
        /// <summary>화자별 섞는 크기: near = 가까이 말 크기(거리), pan = 좌우, radio = 무전 크기(0 = 안 들림), radioDirect = 무전을 옆 사람 목소리로</summary>
        public void SetSpeakerMix(int slot, float near, float pan, float radio, bool radioDirect) { _playback?.SetMix(slot, near, pan, radio, radioDirect); }
        /// <summary>이 슬롯의 지금(마지막) 발화가 가까이 말인가</summary>
        public bool IsSpeakerProximity(int slot) => _playback != null && _playback.IsProximity(slot);
        /// <summary>최근 sec 초 안에 스피커로 누군가의 목소리가 나갔는가</summary>
        public bool PlaybackRecentlyAudible(double sec) => _playback != null && _playback.RecentlyAudible(sec);
        /// <summary>가까이 말 방향감: 반대쪽 귀를 얼마나 줄일지 (0~1). Init 뒤에 부른다</summary>
        public void SetPanDepth(float depth) { if (_playback != null) _playback.PanDepth = Mathf.Clamp01(depth); }
        public int BufferedMs(int slot) => _playback != null ? _playback.BufferedMs(slot) : 0;

        // ───────────── 메인 스레드 루프 ─────────────

        void Update()
        {
            if (!Initialized) return;
            double now = Now;

            _slot.Tick((long)(now * 1000));
            QuickChat.Dispatch();

            if (IsTransmitting)
            {
                if (!openMic && !_txProximity && Policy.ShouldAutoEnd(LocalSpeaker, now)) EndTransmit(TransmitEndReason.TimeLimit); // VOI-107
                else if (!Connected) EndTransmit(TransmitEndReason.Disconnected);
            }

            _source?.Pump(_onFrame);
            if (_dbgSaveAt > 0 && now >= _dbgSaveAt) DebugSave();
            _collector?.Poll(Connected ? Slot : -1, (slot, pcm, prox) => { UtteranceReceived?.Invoke(slot, pcm); UtteranceHeard?.Invoke(slot, pcm, prox); });

            if (now >= _nextWatchdog) { _nextWatchdog = now + 0.5; Mic?.WatchdogTick(); }

            if (_playback != null)
            {
                while (_playback.PlayStarts.TryRead(out int slot, out uint seq, out long playTicks))
                {
                    if (slot != Slot) continue; // 내 음성이 되돌아온 경우만 (릴레이 echo 모드)
                    long sendTicks = _sendTicks[seq & (_sendTicks.Length - 1)];
                    if (sendTicks == 0) continue;
                    double sendMs = sendTicks * 1000.0 / Stopwatch.Frequency, playMs = playTicks * 1000.0 / Stopwatch.Frequency;
                    LastRoundTripMs = (float)(playMs - sendMs);
                    _latencyLog?.Write(sendMs, playMs, Config.TotalDelayMs, slot, markAsBotForDevMetrics);
                }
            }

            if (now >= _nextMetrics)
            {
                _nextMetrics = now + 1.0;
                Metrics.Tick(now, Slot, LastRms, _playback != null ? _playback.MaxBufferedMs() : 0, Config.writeMetricsCsv);
            }
        }

        /// <summary>20ms 프레임마다 (메인 스레드). 발화 감지 후 송신 여부 결정 (VOI-209).</summary>
        void OnFrame(float[] frame, uint counter)
        {
            _lastCounter = counter;
            RawFrameCaptured?.Invoke(frame, counter);

            // 원음 크기로 말/쉼 판단 — 바닥 잡음은 항상 추적(내려갈 땐 빨리, 올라갈 땐 천천히).
            // 상시 채팅의 송신 열기/닫기와 말 사이 게이트에 같이 쓴다 (변환 전에 해야 첫 프레임도 변환됨)
            // 마이크 잠시 끄기 (내 변환 목소리를 스피커로 다시 들려주는 동안 — 그 소리가 다시 마이크로 들어가 되먹임되지 않게)
            if (InputMuted) Array.Clear(frame, 0, frame.Length);
            // 11/28: 말/쉼 판단을 SpeechDetector 로 — 주변 잡음이 있어도 목소리를 잡는다 (예전: 잡음보다 10dB + 자기상관 0.6 → 잡음 속에선 안 나가거나 끊김)
            //   숨소리 거르기(음높이 없는 소리로는 새로 안 열기)는 그대로
            if (_detector == null) _detector = new SpeechDetector(Config.sampleRate, Math.Max(1024, frame.Length));
            _detector.NeedsVoice = gateNeedsVoice;
            _detector.MinRms = Config.minRmsThreshold;
            _detector.LoudDb = llvcGateDb;
            bool rawVoiced = _detector.Push(frame, frame.Length, LlvcGateOpen || IsTransmitting, !InputMuted);
            float rawRms = _detector.LastRms;
            _gateFloor = _detector.Floor;
            TrackEchoPickup(rawRms);
            if (rawVoiced) _gateHold = Math.Max(1, llvcGateHoldMs / Config.frameMs);
            else if (_gateHold > 0) _gateHold--;
            LlvcGateOpen = _gateHold > 0;
            // 변환된 소리에 곱하는 게이트는 더 오래 열어 둔다 — 말 사이 짧은 쉼(낱말 사이)에도 닫히지 않게 (디스코드처럼 말하는 동안은 그대로 다 나감)
            if (rawVoiced) _audioHold = Math.Max(1, gateReleaseMs / Config.frameMs);
            else if (_audioHold > 0) _audioHold--;

            // 상시 채팅(openMic) 또는 대면 음성(proximityOpenMic — V 로 무전 중이 아닐 때만)
            bool radioTx = IsTransmitting && !_txProximity;
            if ((openMic || (proximityOpenMic && !radioTx)) && Connected)
            {
                bool voiced = rawVoiced;
                if (voiced) _openMicLastVoiced = counter;
                if (!IsTransmitting && voiced)
                {
                    if (openMic) BeginTransmit(false);
                    else if (!ProximityMuted && Now >= _proxBlockedUntil
                             && !(proximityHalfDuplex && !(halfDuplexAutoHeadset && _headsetLikely) && PlaybackRecentlyAudible(proximityEchoTailSec)))
                        BeginTransmit(true);
                }
                // 보이스 체인저는 소리를 그만큼 늦게 내보내므로(Seed-VC 약 0.6초) 그 지연만큼 더 기다렸다가 끊는다
                // (안 그러면 변환된 말끝이 아직 나오는 중에 송신이 닫혀 말끝마다 잘렸음)
                else if (IsTransmitting && (int)(counter - _openMicLastVoiced) * Config.frameMs > openMicSilenceMs + OutputLatencyMs)
                    EndTransmit(TransmitEndReason.Released);
            }

            // LLVC 보이스 체인저: 송신 중인 프레임만 변환 (계산량 절약). 켜져 있으면 보이스 스킨은 건너뛴다
            // Beatrice 목소리가 배정돼 있으면 그것만 쓴다 (LLVC·Seed-VC 는 건너뜀)
            bool beaOn = _beatriceOn = EnsureBeatrice();
            if (beaOn) UseBeatriceEngine();
            bool llvcOn = !beaOn && llvcEnabled && (voiceDspOnly || llvcModel != null || voiceMaskLibrary != null);
            if (llvcOn && _llvc == null && !voiceDspOnly) llvcOn = CreateLlvc();   // 가벼운 변조(DSP)는 모델이 필요 없다
            bool remoteOn = !beaOn && llvcEnabled && UpdateRemote();
            CapFpsForGpuVc(remoteOn);
            bool dbg = llvcDebugRecord && IsTransmitting && _dbgN + frame.Length <= _dbgIn.Length;
            if (dbg) Array.Copy(frame, 0, _dbgIn, _dbgN, frame.Length);
            bool llvcRun = (llvcOn || remoteOn || beaOn) && (IsTransmitting || (llvcAlwaysRun && Connected));
            if (llvcRun && beaOn)
            {
                if (dbg) Array.Copy(frame, 0, _dbgModel, _dbgN, frame.Length);
                _beatrice.Listening = rawVoiced;          // 내 음높이는 말하는 동안에만 잰다 (조용할 때의 전원 잡음 60Hz 를 목소리로 재지 않게)
                _beatrice.Process(frame, frame.Length);   // 음높이(반음 이동)까지 모델이 한다 → 피치 이동·기계음 필터 없음
                if (_beatrice.Failed != null)
                {
                    Debug.LogError($"[Voice] Beatrice 목소리 '{_beatrice.VoiceId}' 실행 실패 — 이번 판은 예전 방식(LLVC·Seed-VC)으로 보냅니다: {_beatrice.Failed}");
                    DisposeBeatrice();
                    _beatriceWarned = true;
                    _beatriceOn = false;
                }
                else
                {
                    _beaFrames++;
                    if (_beaFrames <= BeatriceWarmupFrames || (_beaFrames - BeatriceWarmupFrames) % BeatriceWindowFrames == 0)
                        _beaDropMark = _beatrice.DroppedBlocks;   // 준비 시간 동안 버린 것은 없던 일로 / 5초마다 새로 센다
                    // 버린 블록은 계산이 느려서만 생기지 않는다 — 게임 화면이 잠깐 멈췄다 풀리면 마이크 소리가 한꺼번에 들어와서도 버려진다(빠른 PC 에서도).
                    // 그래서 5초 창의 절반 가까이(2.4초 분량)를 버릴 때만 "계속 밀림"으로 보고, 보통은 계산 시간(평균이 블록 길이의 85% 넘음)으로 판단한다
                    int droppedMs = (_beatrice.DroppedBlocks - _beaDropMark) * _beatrice.BlockMs;
                    bool keepsDropping = droppedMs >= BeatriceGiveUpMs;
                    // 11/26 병합: 팀원 새 20ms 모델은 블록당 12~13ms(빠른 PC) — 예전 기준(85%, 3초부터)이면 시작 때 느린 첫 블록이 평균을 끌어올려
                    //   버린 블록이 0인데도 포기했다 → 준비 시간(8초)이 지난 뒤, 평균이 블록 길이의 95%를 넘고 실제로 버리기 시작했을 때만
                    //   11/28: 평균(AvgBlockMs)은 대기열에서 기다린 시간까지 들어가서, 화면이 멈췄다 풀린 직후엔 계산이 빨라도 40ms 로 보였다
                    //   (실측: 이 PC 계산 12ms/20ms 블록인데 판 시작 몇 초 만에 '못 따라감'으로 가벼운 변조에 넘어감 → 그 판 내내 다른 목소리).
                    //   신경망·합성은 서로 다른 스레드라 둘 중 느린 쪽이 블록 길이를 넘어야 정말 못 따라가는 것
                    float computeMs = Math.Max(_beatrice.AvgModelMs, _beatrice.AvgSynthMs);
                    bool tooSlow = _beaFrames > BeatriceWarmupFrames && computeMs > _beatrice.BlockMs * 0.95f && droppedMs >= 400;
                    if (keepsDropping || tooSlow)
                    {
                        // 이 PC 에서는 블록 계산이 실시간을 못 따라간다 → 소리가 거의 다 버려져 무음이 된다
                        float target = _beatrice.TargetF0;
                        string why = $"Beatrice 계산이 실시간을 못 따라감 (블록 {_beatrice.BlockMs}ms 에 계산 {computeMs:0}ms·대기 포함 {_beatrice.AvgBlockMs:0}ms, 최근 5초에 버린 블록 {_beatrice.DroppedBlocks - _beaDropMark})";
                        DisposeBeatrice();
                        _beatriceWarned = true;
                        _beatriceOn = false;
                        GoLight(why, target);
                    }
                }
            }
            else if (llvcRun && remoteOn)
            {
                _pitchDelay = 0;                       // Seed-VC 는 음높이까지 알아서 바꿈 → 피치 이동 없이 원음 그대로
                _remote.Quiet = !LlvcGateOpen;         // 쉬는 중일 때만 기다리는 시간을 줄인다 (말하는 중에 바꾸면 소리가 튐)
                if (dbg) Array.Copy(frame, 0, _dbgModel, _dbgN, frame.Length);
                _remote.Process(frame, frame.Length, counter);
            }
            else if (llvcRun)
            {
                ApplyLlvcPitch(frame, frame.Length); // 1) 음높이를 목표 목소리 쪽으로
                if (dbg) Array.Copy(frame, 0, _dbgModel, _dbgN, frame.Length); // = LLVC 모델에 들어가는 소리
                if (!voiceDspOnly)
                {
                    _llvc.Process(frame, frame.Length);  // 2) 음색을 목표 목소리로
                    // 메인 스레드에서 도는 계산이라 느린 PC 에서는 게임이 버벅이고 소리도 끊긴다 → 가벼운 변조로 바꾼다 (11/25 v3)
                    float chunkMs = _llvc.ChunkSamples * 1000f / Config.sampleRate;
                    if (_llvc.Steps > 60 && _llvc.AvgStepMs > chunkMs * llvcSlowRatio)
                        GoLight($"LLVC 계산이 느림 (조각 {chunkMs:0}ms 에 평균 {_llvc.AvgStepMs:0}ms)", llvcTargetF0);
                }
                if (llvcBuzzFilter && !voiceDspOnly) _buzz.Process(frame, 0, frame.Length); // 2-1) 1kHz 배수 기계음 제거 (16kHz, 리샘플 전)
            }
            if (llvcRun && llvcGate) ApplyGate(frame, frame.Length, _audioHold > 0); // 3) 쉴 때는 무음 (말하는 동안은 열어 둠)
            if (dbg) { Array.Copy(frame, 0, _dbgSent, _dbgN, frame.Length); _dbgN += frame.Length; }

            // 보이스 스킨: 모든 프레임에 연속으로 적용 (상태가 있는 필터라 프레임을 건너뛰면 안 된다)
            if (!llvcOn && !beaOn && Config.voiceSkinEnabled && !skipSkin)
            {
                float st = skinOverrideSemitones > -98f ? skinOverrideSemitones
                         : (Connected && Config.skinSemitones != null && Config.skinSemitones.Length > 0
                            ? Config.skinSemitones[Slot % Config.skinSemitones.Length] : 0f);
                if (_skin == null) _skin = new VoiceSkin(Config.sampleRate, st);
                else if (Math.Abs(_skin.Semitones - st) > 0.001f) _skin.SetSemitones(st);
                _skin.IntonationKeep = Config.intonationKeep;
                // 목표 높이 맞추기: 반음 이동 대신 평균 높이·억양 폭을 목표값으로 (수동 반음 고정이 있으면 그쪽 우선)
                bool norm = Config.pitchNormalize && skinOverrideSemitones <= -98f
                            && Config.skinTargetF0 != null && Config.skinTargetF0.Length > 0;
                _skin.TargetF0 = norm ? Config.skinTargetF0[(Connected ? Slot : 0) % Config.skinTargetF0.Length] : 0f;
                _skin.TargetIntonationSt = norm ? Config.intonationTargetSemitones : 0f;
                _skin.Process(frame, frame.Length);
            }

            // 11/26: 보내는 소리 크기 (봇 목소리가 사람보다 작게 들렸다). 0.8 위는 부드럽게 눌러 찢어지지 않게
            float og = outputGain;
            if (autoLevelRms > 0f)
            {
                // 11/30: 사람 목소리가 봇보다 작게 들렸다 (봇은 말소리 크기를 맞춘 뒤 3배, 사람은 마이크 크기 그대로).
                //   말하는 동안의 프레임 크기를 따라가며 목표 크기가 되도록 곱한다.
                //   · 지금 기준의 30% 가 넘는 프레임(= 내 말소리)만 따라간다: 커질 땐 빨리, 작아질 땐 2초쯤에 걸쳐
                //   · 그보다 작은 프레임(말 사이 쉼, 주변 사람 말)은 기준을 거의 안 내린다 (30초쯤에 절반) — 주변 소리를 내 말소리로 알고 키우지 않게.
                //     다만 기침·웃음처럼 큰 소리 한 번에 기준이 올라가 붙어 버리지는 않게 조금씩은 내린다
                float fr = Pcm16Encoder.Rms(frame, frame.Length);
                if (IsTransmitting && _audioHold > 0 && fr > 0.01f)
                {
                    if (_autoLvl <= 0f) _autoLvl = fr;
                    else if (fr >= _autoLvl * 0.3f) _autoLvl += (fr - _autoLvl) * (fr > _autoLvl ? 0.08f : 0.01f);
                    else _autoLvl *= 0.9995f;
                    float want = Mathf.Clamp(autoLevelRms / Mathf.Max(_autoLvl, 1e-4f), 1f, Mathf.Max(1f, autoLevelMaxGain));
                    _autoGain += (want - _autoGain) * (want < _autoGain ? 0.2f : 0.02f);   // 갑자기 큰 소리엔 바로 줄이고, 키울 땐 천천히
                }
                og *= _autoGain;
            }
            if (Math.Abs(og - 1f) > 0.001f)
                for (int i = 0; i < frame.Length; i++)
                {
                    float x = frame[i] * og, a = Math.Abs(x);
                    frame[i] = a <= 0.8f ? x : Math.Sign(x) * (0.8f + 0.2f * (float)Math.Tanh((a - 0.8f) / 0.2f));
                }

            float rms = Pcm16Encoder.Rms(frame, frame.Length);
            LastRms = rms;

            // 바닥 레벨 추적: 송신 중이 아닐 때만. 내려갈 땐 빠르게, 올라갈 땐 아주 천천히(약 20초)
            if (!IsTransmitting)
                _noiseFloor += (rms - _noiseFloor) * (rms < _noiseFloor ? 0.05f : 0.001f);
            EffectiveThreshold = Config.adaptiveThreshold
                ? Mathf.Clamp(_noiseFloor * Config.noiseFloorMultiplier, Config.minRmsThreshold, Config.rmsThreshold)
                : Config.rmsThreshold;
            IsVoiced = rms >= EffectiveThreshold;

            // 프리롤 버퍼: 최근 몇 프레임을 항상 보관
            int pi = (int)(counter % (uint)_preRoll.Length);
            Array.Copy(frame, _preRoll[pi], Config.FrameSamples);
            _preRollSeq[pi] = counter;

            if (!IsTransmitting || !Connected) return;

            if (IsVoiced)
                _hangUntil = counter + (uint)Math.Max(0, Config.vadHangoverMs / Config.frameMs);

            // 첫 프레임은 무조건 보낸다 — 수신 측 재생 시각의 기준점
            // 채널 유지: 송신 중 침묵이 길어져도 300ms 마다 한 장은 보낸다.
            // 안 보내면 수신 측이 "말이 끝났다"고 판단해(0.6초) 한 번의 송신이 두 번으로 쪼개진다.
            bool keepAlive = (int)(counter - _lastSentCounter) >= Math.Max(1, 300 / Config.frameMs);
            // 보이스 체인저 모드: 쉬는 구간은 이미 게이트가 무음으로 만들었으므로 송신 중엔 전부 보낸다.
            // (변환된 소리 크기로 다시 말/쉼을 판정하면 작게 변환된 음절이 통째로 빠져 발음이 뭉개졌음)
            bool send = _sendStartFlag || (int)(_hangUntil - counter) >= 0 || keepAlive || (llvcRun && llvcGate);
            if (!send) return; // 무음 구간은 보내지 않는다. seq 간격으로 수신 측이 침묵 길이를 복원한다

            byte flags = 0;
            if (_sendStartFlag) { flags |= VoicePacket.FlagStart; _sendStartFlag = false; }
            else if (IsVoiced && (int)(counter - _lastSentCounter) > 1)
            {
                // 무음 뒤 다시 말이 시작됨 → 직전 프레임(자음 앞부분)을 먼저 보낸다 (seq 가 앞이라 수신 측이 제자리에 끼운다)
                uint from = counter - (uint)(_preRoll.Length - 1);
                if ((int)(from - (_lastSentCounter + 1)) < 0) from = _lastSentCounter + 1;
                for (uint c = from; c != counter; c++)
                {
                    int i = (int)(c % (uint)_preRoll.Length);
                    if (_preRollSeq[i] == c) SendFrame(_preRoll[i], c, 0);
                }
            }
            SendFrame(frame, counter, flags);
            _lastSentCounter = counter;
        }

        bool _llvcWarned;

        // 플레이 중 인스펙터에서 voiceMask 를 바꾸면 바로 새 목소리로 (테스트용)
        void OnValidate()
        {
            if (Application.isPlaying && _llvc != null && ActiveVoiceMask != "" && voiceMask != ActiveVoiceMask)
            {
                _llvc.Dispose();
                _llvc = null;
            }
        }

        [Tooltip("Seed-VC(GPU 서버)를 쓰는 동안 Unity 화면 프레임을 이 값으로 제한 (0 = 제한 없음).\n" +
                 "Unity 가 GPU 를 같이 쓰면 변환이 2배 이상 느려져 끊기고 기계음이 났음 (혼자 115ms → Unity 켜면 270ms / 300ms 블록)")]
        public int seedVcFpsCap = 30;
        bool _fpsCapped; int _fpsPrev, _vsyncPrev;

        void CapFpsForGpuVc(bool on)
        {
            on &= seedVcFpsCap > 0;
            if (on && !_fpsCapped)
            {
                _fpsPrev = Application.targetFrameRate; _vsyncPrev = QualitySettings.vSyncCount;
                QualitySettings.vSyncCount = 0; Application.targetFrameRate = seedVcFpsCap; _fpsCapped = true;
            }
            else if (!on && _fpsCapped)
            {
                Application.targetFrameRate = _fpsPrev; QualitySettings.vSyncCount = _vsyncPrev; _fpsCapped = false;
            }
        }

        /// <summary>보이스 체인저가 소리를 늦게 내보내는 시간 (ms). 송신을 닫을 때 이만큼 더 기다린다</summary>
        public int OutputLatencyMs
        {
            get
            {
                int d = _beatriceOn && _beatrice != null ? _beatrice.TotalLatencySamples + _beatrice.StretchSamples   // 11/28: 밀려서 늘어난 지연까지
                      : _remoteWasOn && _remote != null ? _remote.LatencySamples
                      : (_llvc != null && llvcEnabled && !voiceDspOnly ? _llvc.LatencySamples : 0) + _pitchDelay;
                return d * 1000 / Math.Max(1, Config.sampleRate);
            }
        }

        /// <summary>게이트: 원음 판단(open)을 LLVC 지연만큼 늦춰서 변환된 소리에 곱한다. 열릴 땐 빠르게(약 1ms), 닫힐 땐 천천히(약 50ms)</summary>
        void ApplyGate(float[] frame, int n, bool open)
        {
            int delay = _beatriceOn && _beatrice != null ? _beatrice.TotalLatencySamples
                      : _remoteWasOn && _remote != null ? _remote.LatencySamples
                      : (_llvc != null && !voiceDspOnly ? _llvc.LatencySamples : 0) + _pitchDelay; // 피치 이동(PSOLA) 지연까지 맞춤
            // 11/28: Beatrice 가 밀려서 소리를 늦춰 내보내는 동안은 게이트도 그만큼 늦춘다 (안 그러면 늦게 나온 말끝이 닫힌 게이트에 잘림)
            int room = _beatriceOn && _beatrice != null ? _beatrice.MaxStretchSamples : 0;
            int baseDelay = delay;
            if (room > 0) delay += Math.Min(room, _beatrice.StretchSamples);
            // 미리 열기: 판정을 lookahead 만큼 앞당겨 읽는다 (닫힘은 hold 240ms 가 있어 꼬리는 그대로 남음)
            int laMs = _remoteWasOn && _remote != null ? remoteGateLookaheadMs : llvcGateLookaheadMs;
            int la = Math.Min(Config.sampleRate * laMs / 1000, Math.Max(0, delay - n));
            int L = baseDelay + room + n * 2;
            if (_gateQ == null || _gateQ.Length != L) { _gateQ = new float[L]; _gateW = 0; }
            float t0 = open ? 1f : 0f;
            for (int i = 0; i < n; i++) _gateQ[(_gateW + i) % L] = t0;
            for (int i = 0; i < n; i++)
            {
                float t = _gateQ[(_gateW + i - delay + la + L) % L];
                _gateEnv += (t - _gateEnv) * (t > _gateEnv ? 0.06f : 0.0012f);
                frame[i] *= _gateEnv;
            }
            _gateW = (_gateW + n) % L;
        }

        void DebugSave()
        {
            _dbgSaveAt = -1;
            _dbgPlayOn = false;
            try
            {
                string dir = System.IO.Path.Combine(VoiceMetrics.LogDir, "llvc_debug");
                System.IO.Directory.CreateDirectory(dir);
                string stem = System.IO.Path.Combine(dir, DateTime.Now.ToString("HHmmss"));
                if (_dbgRaw != null && _dbgRawN > 0) WriteWav(stem + $"_0_마이크원본_{_dbgRawRate / 1000}k.wav", _dbgRaw, _dbgRawN, _dbgRawRate); // 유니티가 받은 그대로
                WriteWav(stem + "_1_원래목소리.wav", _dbgIn, _dbgN, Config.sampleRate);              // 16k 로 바꾼 직후
                if (_llvc != null) WriteWav(stem + "_1b_모델입력_피치후.wav", _dbgModel, _dbgN, Config.sampleRate); // 피치 이동까지 마친, LLVC 입력
                WriteWav(stem + "_2_변환결과.wav", _dbgSent, _dbgN, Config.sampleRate);   // 다른 사람이 듣는 소리
                bool anyPlay = false;
                for (int i = 0; i < _dbgPlayN && !anyPlay; i += 64) if (Math.Abs(_dbgPlay[i]) > 1e-4f) anyPlay = true;
                if (anyPlay) WriteWav(stem + "_3_스피커.wav", _dbgPlay, _dbgPlayN, AudioSettings.outputSampleRate);
                var m = Metrics.Last;
                Debug.Log($"[Voice] 디버그 녹음 저장 {stem}_*.wav — {(float)_dbgN / Config.sampleRate:0.0}초, LLVC {(_llvc != null ? _llvc.AvgStepMs.ToString("0.0") : "-")}ms/조각, " +
                          $"재생 끊김(언더런) 이번 {m.underrunMsTotal - _dbgUnderrunStart:0}ms / 누적 {m.underrunMsTotal:0}ms, 마이크 유실 {m.lostCaptureFrames}프레임, 버퍼 {m.bufferMs}ms");
            }
            catch (Exception ex) { Debug.LogWarning("[Voice] 디버그 저장 실패: " + ex.Message); }
        }

        /// <summary>마이크 원본 블록 (리샘플 전, 메인 스레드 Pump 안)</summary>
        void OnRawMic(float[] x, int n)
        {
            for (int i = 0; i < n; i++) { _rawPre[_rawPrePos] = x[i]; _rawPrePos = (_rawPrePos + 1) % _rawPre.Length; }
            if (!llvcDebugRecord || !IsTransmitting || _dbgRaw == null) return;
            int m = Math.Min(n, _dbgRaw.Length - _dbgRawN);
            if (m > 0) { Array.Copy(x, 0, _dbgRaw, _dbgRawN, m); _dbgRawN += m; }
        }

        static void WriteWav(string path, float[] x, int n, int sr)
        {
            using (var fs = new System.IO.FileStream(path, System.IO.FileMode.Create))
            using (var w = new System.IO.BinaryWriter(fs))
            {
                w.Write(System.Text.Encoding.ASCII.GetBytes("RIFF")); w.Write(36 + n * 2);
                w.Write(System.Text.Encoding.ASCII.GetBytes("WAVEfmt ")); w.Write(16); w.Write((short)1); w.Write((short)1);
                w.Write(sr); w.Write(sr * 2); w.Write((short)2); w.Write((short)16);
                w.Write(System.Text.Encoding.ASCII.GetBytes("data")); w.Write(n * 2);
                for (int i = 0; i < n; i++) w.Write((short)Mathf.Clamp(x[i] * 32767f, -32768f, 32767f));
            }
        }

        /// <summary>GPU 변환 서버 연결 관리. true = 이번 프레임은 서버로 변환</summary>
        bool UpdateRemote()
        {
            if (vcEngine == VcEngine.Llvc)
            {
                if (_remote != null) { _remote.Dispose(); _remote = null; }
                return SetEngine(false);
            }
            if (_remote == null) _remote = new RemoteVcStreamer(seedVcPort, Config.FrameSamples, seedVcExtraFrames) { Voice = (int)voiceGender };
            _remote.Poll();
            _remote.Hello();
            return SetEngine(_remote.Ready && _remote.Alive);
        }

        bool SetEngine(bool remote)
        {
            string name = remote ? "Seed-VC (GPU 서버)" : voiceDspOnly ? "가벼운 변조 (DSP)" : "LLVC (CPU)";
            if (name != ActiveEngine)
            {
                if (ActiveEngine != "") Debug.Log($"[Voice] 변환 엔진 전환: {ActiveEngine} → {name}");
                else Debug.Log($"[Voice] 변환 엔진: {name}");
                ActiveEngine = name;
                if (remote && !_remoteResetDone) { _remote.Reset(); _remoteResetDone = true; } // 처음 한 번만 (매번 하면 서버가 블록을 못 채움)
            }
            _remoteWasOn = remote;
            return remote;
        }

        bool CreateLlvc()
        {
            ModelAsset model = llvcModel;
            ActiveVoiceMask = "";
            var e = voiceMaskLibrary != null ? voiceMaskLibrary.Find(voiceMask) : null;
            if (e != null && e.model != null)
            {
                model = e.model;
                llvcTargetF0 = e.targetF0;
                ActiveVoiceMask = e.id;
            }
            if (model == null)
            {
                if (!_llvcWarned) Debug.LogWarning($"[Voice] LLVC 모델 없음 — voiceMask '{voiceMask}' 를 목록에서 못 찾았고 llvcModel 도 비어 있음");
                _llvcWarned = true;
                return false;
            }
            _llvc = new LlvcStreamer(model, llvcBackend, Config.FrameSamples);
            Debug.Log($"[Voice] LLVC 준비 — 목소리 {(ActiveVoiceMask != "" ? ActiveVoiceMask : model.name)}, 형식 {_llvc.Format}, {llvcBackend}, " +
                      $"조각 {_llvc.ChunkSamples}샘플, 지연 {_llvc.LatencySamples * 1000 / Config.sampleRate}ms, 목표 음높이 {llvcTargetF0:0}Hz, 피치 {llvcPitchMode}");
            return true;
        }

        /// <summary>LLVC 에 넣기 전 피치 이동 (20ms 창 딜레이 라인 — 팀원 pitchshift 와 같은 설정). 억양은 그대로 둔다</summary>
        void ApplyLlvcPitch(float[] frame, int n)
        {
            _pitchDelay = 0;
            if (llvcPitchMode == LlvcPitchMode.Off) return;
            // 10/24: 음높이까지 학습한 모델(Seed-VC 로 증류한 cv2_night 등)은 목표 음높이 0 → 피치 이동 없이 원래 목소리 그대로
            if (llvcPitchMode == LlvcPitchMode.Auto && llvcTargetF0 <= 0f) return;
            if (_llvcTracker == null) _llvcTracker = new PitchTracker(Config.sampleRate);
            _llvcTracker.Push(frame, n); // 변조 전 원음으로 측정 (PSOLA 가 주기를 알아야 해서 Manual 에서도 잰다)
            float cur = llvcPitchShifter == LlvcPitchShifter.Psola ? (_psola != null ? _psola.Semitones : 0f)
                      : llvcPitchShifter == LlvcPitchShifter.TeamYin ? (_teamPs != null ? _teamPs.Semitones : 0f)
                                                                     : (_llvcPitch != null ? _llvcPitch.Semitones : 0f);
            float st;
            if (llvcPitchMode == LlvcPitchMode.Manual) st = llvcManualSemitones;
            else
            {
                // Auto: 내 중앙 음높이(최근 약 3초 유성음)를 재서 목표 음높이까지 정수 반음으로 이동 (팀원 README 규칙)
                float userF0 = _llvcTracker.VoicedCount >= 25 && _llvcTracker.MedianF0 > 0f ? _llvcTracker.MedianF0 : llvcUserF0Guess;
                st = cur;
                if (userF0 > 0f && llvcTargetF0 > 0f)
                {
                    float want = 12f * Mathf.Log(llvcTargetF0 / userF0, 2f);
                    // 경계에서 왔다갔다 안 하게 + 모음 도중엔 안 바꿈(바꾸면 음높이가 계단처럼 툭 바뀜) — 무성음·쉼에서만 갱신
                    if (Math.Abs(want - st) > 0.7f && (_llvcTracker.LastF0 <= 0f || cur == 0f)) st = Mathf.Clamp(Mathf.Round(want), -14f, 14f);
                }
            }
            if (llvcPitchShifter == LlvcPitchShifter.Psola)
            {
                if (_psola == null) _psola = new PsolaShifter(Config.sampleRate);
                if (Math.Abs(_psola.Semitones - st) > 0.001f) _psola.SetSemitones(st);
                _psola.Formant = voiceDspOnly ? voiceDspFormant : 1f;
                _psola.Process(frame, n, _llvcTracker.LastF0);
                _pitchDelay = _psola.Delay;
            }
            else if (llvcPitchShifter == LlvcPitchShifter.TeamYin)
            {
                if (_teamPs == null)
                {
                    _teamPs = new VoicePitchShifter();
                    float uf = _llvcTracker.MedianF0 > 0f ? _llvcTracker.MedianF0 : (llvcUserF0Guess > 0f ? llvcUserF0Guess : 150f);
                    _teamPs.Configure(st, uf);
                }
                else if (Math.Abs(_teamPs.Semitones - st) > 0.001f) _teamPs.SetSemitones(st);
                _teamPs.Process(frame, 0, n);
                _pitchDelay = 160; // 평균 지연 약 10ms (창 20ms 의 절반)
            }
            else
            {
                if (_llvcPitch == null) _llvcPitch = new VoiceSkin(Config.sampleRate, 0f, 20) { IntonationKeep = 1f, TargetF0 = 0f };
                if (Math.Abs(_llvcPitch.Semitones - st) > 0.001f) _llvcPitch.SetSemitones(st);
                _llvcPitch.Process(frame, n);
            }
        }

        void SendFrame(float[] frame, uint seq, byte flags)
        {
#if UNITY_EDITOR || DEVELOPMENT_BUILD
            if (markAsBotForDevMetrics) flags |= VoicePacket.FlagBotDev;
#endif
            if (_txProximity) flags |= VoicePacket.FlagProximity;   // 끝 패킷까지 이번 발화의 채널 그대로
            VoicePacket.WriteHeader(_pkt, Slot, flags, _tx++, seq);
            Pcm16Encoder.Encode(frame, Config.FrameSamples, _pkt, VoicePacket.HeaderSize);
            _sendTicks[seq & (_sendTicks.Length - 1)] = Stopwatch.GetTimestamp();
            _udp.Send(_pkt, VoicePacket.Size);
            Metrics.OnSent();
            FrameSent?.Invoke(frame, seq, flags);
        }

        // ───────────── 오디오 스레드 ─────────────

        void OnAudioFilterRead(float[] data, int channels)
        {
            if (_playbackReady) _playback.Render(data, channels);
            if (_dbgPlayOn && _dbgPlay != null)
            {
                _dbgPlayCh = channels;
                int frames = data.Length / channels, k = _dbgPlayN;
                for (int i = 0; i < frames && k < _dbgPlay.Length; i++) _dbgPlay[k++] = data[i * channels];
                _dbgPlayN = k;
            }
        }

        // ───────────── 종료 ─────────────

        public void Shutdown()
        {
            if (!Initialized) return;
            EndTransmit(TransmitEndReason.Shutdown);
            if (_dbgSaveAt > 0) DebugSave(); // 플레이를 멈춰도 마지막 녹음은 저장
            _playbackReady = false;
            _slot?.Leave();
            _udp?.Dispose();
            Mic?.Stop();
            _llvc?.Dispose();
            _llvc = null;
            DisposeBeatrice();
            _remote?.Dispose();
            _remote = null;
            Metrics?.Dispose();
            _latencyLog?.Dispose();
            Initialized = false;
        }

        void OnDestroy() => Shutdown();
        void OnApplicationQuit() => Shutdown();
    }
}
