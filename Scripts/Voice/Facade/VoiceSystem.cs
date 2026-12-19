using System;
using CatchTheThief.Voice.Policy;
using UnityEngine;
using Engine = CTT.Voice.VoiceSystem;
using EngineConfig = CTT.Voice.VoiceConfig;
using EngineRelayHost = CTT.Voice.VoiceRelayHost;
using DenyReason = CTT.Voice.DenyReason;

namespace CatchTheThief.Voice.Facade
{
    /// <summary>슬롯 화자가 듣는 사람(이 PC 플레이어) 기준 어디 있나. rel = 듣는 사람 기준 위치(x 오른쪽, z 앞, m), sameTeam = 같은 편 무전이 들리는가.
    /// 모르면 false (그러면 거리 없이 예전처럼: 가까이 말 전체 크기, 무전은 같은 편만)</summary>
    public delegate bool VoiceSpatialFn(int slot, out Vector3 rel, out bool sameTeam);

    public interface IVoiceSystem
    {
        /// <summary>VOI-101 음성 서브시스템 초기화. 쿨다운/송신 제한/퀵챗 간격은 게임 TimerTable에서 넘겨받는다.</summary>
        void Init(VoiceConfig config, float radioCooldownSec, float maxTransmitSec, float quickChatGapSec);
        /// <summary>V 키 누름 (무전 PTT 시작). 쿨다운 중이면 false와 사유. 가까이 말하던 중이면 무전으로 바뀐다.</summary>
        bool BeginTransmit(out string reason);
        /// <summary>V 키 뗌 (PTT 종료).</summary>
        void EndTransmit();
        /// <summary>F 휠에서 고른 퀵챗 전송.</summary>
        bool SendQuickChat(int presetId, out string reason);
        /// <summary>매 프레임 호출: 1회 송신 제한 자동 종료 (VOI-107).</summary>
        void Tick(double now);
        /// <summary>매치 종료·씬 전환 때 소켓·마이크·모델을 정리한다 (MatchManager.OnDestroy).</summary>
        void Shutdown();

        /// <summary>이 클라이언트가 말하는 슬롯 (로컬 테스트에서는 조작 캐릭터가 바뀔 때마다 갱신).</summary>
        int LocalSpeaker { get; set; }
        IVoiceChannelPolicy Policy { get; }
        IQuickChatService QuickChat { get; }
        VoiceConfig Config { get; }
        bool IsReceiving { get; }
        /// <summary>음성 엔진이 릴레이에 붙어 말할 수 있는 상태인가 (HUD 표시용). 엔진이 없으면 false.</summary>
        bool Connected { get; }
        /// <summary>이 PC 마이크가 릴레이에서 쓰는 슬롯 (안 붙었으면 -1). 보통 LocalSpeaker 와 같지만 F2 로 캐릭터를 바꾸면 달라진다</summary>
        int RelaySlot { get; }
        double Now { get; }

        event Action<int> TransmitStarted;
        event Action<int, bool> TransmitEnded;   // (speaker, 1회 제한으로 자동 종료했는가)

        /// <summary>내가 말할 때마다(무전이든 가까이든), 보이스 체인저를 거치기 전 원래 목소리(16kHz, 앞 0.3초·뒤 0.2초 포함)를 한 덩어리로 + 가까이 말인가.
        /// 봇이 받아쓸 때 쓴다 — 가면 씌운 소리는 사람 귀엔 괜찮아도 받아쓰기는 자주 틀린다 (11/13 시험).</summary>
        event Action<float[], bool> LocalRawUtterance;
        /// <summary>무전을 들을 슬롯 규칙 (같은 편 무전만). null 이면 다 듣는다. 내 슬롯(echo)은 항상 들림</summary>
        void SetAudibleFilter(Func<int, bool> audible);
        /// <summary>대면(가까이) 음성: 슬롯 화자 위치 → 거리 크기·좌우 방향 (11/14)</summary>
        void SetSpatial(VoiceSpatialFn spatial);
        /// <summary>내가 지금 V 없이 가까이 말하는 중인가 (HUD)</summary>
        bool TalkingNearby { get; }
        /// <summary>지금 누군가의 가까이 말이 들리는 중인가 (HUD)</summary>
        bool HearingNearby { get; }
        /// <summary>가까이 말을 잠시 막는다 (메뉴·설정 창 등). 켜면 하던 가까이 송신도 닫는다</summary>
        bool NearbyMuted { get; set; }
        /// <summary>마이크 원음 크기 (RMS). 송신하는데 계속 0 근처면 마이크가 안 들어오는 것</summary>
        float MicLevel { get; }
        /// <summary>마이크 크기 (설정 화면의 값, 1 = 그대로). 바꾸면 바로 적용된다</summary>
        float MicGain { get; set; }

        /// <summary>게임 시작: 슬롯마다 가면 목소리(Beatrice)를 무작위로 나눠 준다. 같은 seed 면 모든 PC 에서 같은 배정 (호스트가 정해 참가자에게 보낸다)</summary>
        void AssignVoices(int seed, int slots);
        /// <summary>참가자 PC: 호스트가 보내 준 슬롯별 목소리 id 를 그대로 쓴다 (모든 PC 가 같은 배정)</summary>
        void SetVoices(string[] bySlot);
        /// <summary>봇 자리: 봇의 성별에 맞는 가면을 가져온다. 배정된 것이 안 맞으면 아직 봇이 잡지 않은 자리의 맞는 가면과 바꾼다. 돌려주는 값 = 이 슬롯의 목소리 id</summary>
        string ClaimVoice(int slot, bool female);
        /// <summary>그 슬롯에 배정된 가면 목소리 id. 배정이 없으면(기능 꺼짐·목록 없음) 빈 문자열</summary>
        string VoiceOf(int slot);
        /// <summary>참가자 PC: 호스트가 게임 연결로 넘겨 준 음성 패킷 한 개를 엔진에 넣는다</summary>
        void TunnelReceive(byte[] data, int n);
    }

    /// <summary>
    /// 음성 서브시스템 진입점 (설계 4.4.4 VoiceSystem, Facade). 게임 코드는 이 인터페이스 하나만 안다.
    ///
    /// 역할 나누기
    ///   · 규칙(쿨다운 15초 · 1회 송신 8초 · 퀵챗 도배)은 여기서 게임 TimerTable 값으로 판정한다 — 사람·봇 공통.
    ///   · 실제 소리(마이크 → 보이스 체인저 → UDP 릴레이 → 지터 버퍼 → 재생)는 Engine/ 폴더의 CTT.Voice.VoiceSystem 이 맡는다.
    ///     엔진은 Init 때 "VoiceEngine" 오브젝트로 만들어 붙이고, 엔진 자체의 규칙은 전부 허용으로 꺼서 판정이 두 번 되지 않게 한다.
    ///   · VoiceConfig.engine 이 비어 있으면 예전처럼 규칙만 동작하는 로컬 버전으로 돈다 (소리 없음).
    ///
    /// 대면(가까이) 음성 (11/14): V 를 안 누르고 말하면 엔진이 말소리를 감지해 '가까이' 패킷(FlagProximity)으로 보낸다 — 쿨다운·8초 제한 없음.
    ///   받는 쪽은 SetSpatial 로 받은 거리·방향으로 크기와 좌우를 정한다 (무전 효과 없음). V = 무전 (규칙 그대로, 같은 편만, 지지직).
    ///   같은 편이 바로 옆에서 무전하면 무전기 소리 대신 그 사람 목소리로, 상대 편도 가까이 있으면 무전하는 목소리가 들린다 (설정).
    /// 아직 안 한 것: 릴레이 슬롯 ↔ 게임 슬롯 매핑(지금은 같다고 봄), 벽 너머 소리 줄이기.
    /// </summary>
    public class VoiceSystem : IVoiceSystem
    {
        double now;
        Engine engine;
        GameObject engineGo;
        QuickChatService quickChat;

        int localSpeaker;
        /// <summary>게임 슬롯. 엔진이 릴레이에 붙을 때 이 번호를 요청해서 릴레이 슬롯 = 게임 슬롯이 되게 한다.</summary>
        public int LocalSpeaker
        {
            get { return localSpeaker; }
            set { localSpeaker = value; if (engine != null) engine.SetWantedSlot(value); ApplyLocalVoice(); }
        }

        // ── 가면 목소리 무작위 배정 ──
        string[] voiceBySlot = new string[0];
        bool[] claimed = new bool[0];   // 봇이 성별을 맞춰 잡은 자리 (다른 봇이 다시 바꿔 가지 못한다)

        bool VoicesEnabled { get { var c = Config; return c != null && c.voiceChanger && c.randomVoicePerPlayer && c.beatriceVoices != null; } }

        public void AssignVoices(int seed, int slots)
        {
            if (!VoicesEnabled) { voiceBySlot = new string[0]; claimed = new bool[0]; return; }
            voiceBySlot = Config.beatriceVoices.Deal(slots, seed);
            claimed = new bool[voiceBySlot.Length];
            Debug.Log("[Voice] 가면 목소리 무작위 배정 (seed " + seed + "): " + DescribeVoices());
            ApplyLocalVoice();
        }

        public void SetVoices(string[] bySlot)
        {
            if (!VoicesEnabled || bySlot == null) { voiceBySlot = new string[0]; claimed = new bool[0]; return; }
            voiceBySlot = (string[])bySlot.Clone();
            claimed = new bool[voiceBySlot.Length];
            Debug.Log("[Voice] 가면 목소리 배정 (호스트가 정함): " + DescribeVoices());
            ApplyLocalVoice();
        }

        public string ClaimVoice(int slot, bool female)
        {
            if (slot < 0 || slot >= voiceBySlot.Length) return "";
            if (CTT.Voice.BeatriceVoiceLibrary.IsFemale(voiceBySlot[slot]) != female)
            {
                int other = -1;
                for (int i = 0; i < voiceBySlot.Length && other < 0; i++)
                    if (i != slot && !claimed[i] && CTT.Voice.BeatriceVoiceLibrary.IsFemale(voiceBySlot[i]) == female) other = i;
                if (other < 0)
                    Debug.LogWarning("[Voice] 슬롯 " + slot + " 봇(" + (female ? "여" : "남") + ")에게 줄 같은 성별 가면이 남지 않음 — " + voiceBySlot[slot] + " 그대로 씁니다");
                else
                {
                    string t = voiceBySlot[slot]; voiceBySlot[slot] = voiceBySlot[other]; voiceBySlot[other] = t;
                    Debug.Log("[Voice] 봇 성별에 맞춰 가면 교환: 슬롯 " + slot + " ↔ 슬롯 " + other + " → " + DescribeVoices());
                    ApplyLocalVoice();   // 내 자리와 바꿨으면 내 목소리도 바뀐다
                }
            }
            claimed[slot] = true;
            return voiceBySlot[slot];
        }

        public string VoiceOf(int slot)
        {
            return slot >= 0 && slot < voiceBySlot.Length ? voiceBySlot[slot] ?? "" : "";
        }

        /// <summary>지금 내 변환기(Beatrice)의 부하: 블록 길이 · 블록 하나 계산 평균 · 버린 블록. 계산 평균이 블록 길이의 70% 를 넘으면 더 큰 블록 모델로 (F1 개발자 메뉴, 11/27)</summary>
        public string ChangerStats
        {
            get
            {
                var b = engine != null ? engine.Beatrice : null;
                if (b == null) return "";
                return "블록 " + b.BlockMs + "ms · 계산 평균 " + b.AvgBlockMs.ToString("0.0") + "ms · 버린 블록 " + b.DroppedBlocks + " · 변환 지연 " + engine.OutputLatencyMs + "ms";
            }
        }

        /// <summary>
        /// Beatrice 출력 대기 시간(ms). 낮은 지연 모델(_ll10)은 이 값을 줄여야 실제 지연이 줄어든다 — 너무 줄이면 소리가 끊긴다.
        /// 이번 실행에만 적용된다 (설정 에셋은 그대로). 바꾸면 모델을 다시 불러온다 (F1 개발자 메뉴, 11/27)
        /// </summary>
        public int ChangerWaitMs
        {
            get { return engine != null ? engine.beatriceLatencyMs : 0; }
            set
            {
                if (engine == null) return;
                int v = Mathf.Clamp(value, 30, 300);
                if (v == engine.beatriceLatencyMs) return;
                engine.beatriceLatencyMs = v;
                Debug.Log("[Voice] Beatrice 출력 대기 → " + v + "ms (이번 실행에만)");
                engine.RetryBeatrice();
            }
        }

        /// <summary>고를 수 있는 가면 목소리 id (이름순). 보이스 체인저·무작위 배정이 꺼져 있거나 목록이 없으면 빈 배열 (F1 개발자 메뉴, 11/27)</summary>
        public string[] AvailableVoices()
        {
            if (!VoicesEnabled) return new string[0];
            var ids = new System.Collections.Generic.List<string>();
            foreach (var e in Config.beatriceVoices.entries) if (e != null && e.Usable) ids.Add(e.id);
            ids.Sort(string.CompareOrdinal);
            return ids.ToArray();
        }

        /// <summary>
        /// 내 자리(지금 조작하는 슬롯)의 가면 목소리를 직접 고른다 (F1 개발자 메뉴, 11/27). 바로 다음 프레임부터 새 모델로 변환한다.
        /// 변환은 말하는 쪽 PC 에서 하므로 다른 PC 에는 바뀐 목소리가 그대로 들린다 (다른 PC 의 배정표 표시는 바뀌지 않는다).
        /// </summary>
        public bool SetLocalVoice(string id)
        {
            if (!VoicesEnabled || localSpeaker < 0 || localSpeaker >= voiceBySlot.Length) return false;
            if (Config.beatriceVoices.Find(id) == null) return false;
            voiceBySlot[localSpeaker] = id;
            Debug.Log("[Voice] 내 가면 목소리 변경 → 슬롯 " + localSpeaker + " = " + id + "  (" + DescribeVoices() + ")");
            if (engine != null) engine.RetryBeatrice();   // 이 판에 가벼운 변조로 넘어가 있었어도 고른 모델부터 다시 시도한다
            ApplyLocalVoice();
            return true;
        }

        /// <summary>내 마이크 목소리를 지금 조작하는 슬롯의 가면으로 (F2 로 캐릭터를 바꾸면 목소리도 그 캐릭터 것으로)</summary>
        void ApplyLocalVoice()
        {
            if (engine == null || voiceBySlot.Length == 0) return;
            engine.SetBeatriceVoice(VoiceOf(localSpeaker));
        }

        string DescribeVoices()
        {
            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < voiceBySlot.Length; i++) sb.Append(i > 0 ? ", " : "").Append("슬롯 ").Append(i).Append(" = ").Append(voiceBySlot[i]);
            return sb.ToString();
        }
        public IVoiceChannelPolicy Policy { get; private set; }
        public IQuickChatService QuickChat { get { return quickChat; } }
        public VoiceConfig Config { get; private set; }
        public bool IsReceiving { get; private set; }
        public bool Connected { get { return engine != null && engine.Connected; } }
        public int RelaySlot { get { return engine != null && engine.Connected ? engine.Slot : -1; } }
        public double Now { get { return now; } }

        public event Action<int> TransmitStarted;
        public event Action<int, bool> TransmitEnded;

        /// <summary>참가자 PC: Init 전에 넣으면 이 PC 는 릴레이를 열지 않고, 음성 패킷을 이 함수(게임 연결)로 호스트에 보낸다</summary>
        public Action<byte[], int> TunnelSend;
        /// <summary>온라인 방(호스트·참가자)인가 — Init 전에 넣는다. 켜면 수신 여유를 onlineJitterMs 로 늘린다</summary>
        public bool Online;
        public void TunnelReceive(byte[] data, int n) { if (engine != null) engine.TunnelReceive(data, n); }
        /// <summary>11/27 진단: 받는 쪽 음성 계측 (늦게 와서 버림·늦춰서 이어 붙임·유실·끊긴 시간). 없으면 null</summary>
        public CTT.Voice.VoiceMetrics.Snapshot? ReceiveMetrics { get { return engine != null && engine.Metrics != null ? engine.Metrics.Last : (CTT.Voice.VoiceMetrics.Snapshot?)null; } }

        public void Init(VoiceConfig config, float radioCooldownSec, float maxTransmitSec, float quickChatGapSec)
        {
            Config = config;
            int maxRepeat = config != null ? config.quickChatMaxRepeat : 3;
            Policy = new VoiceChannelPolicy(radioCooldownSec, maxTransmitSec, quickChatGapSec, maxRepeat);
            quickChat = new QuickChatService(Policy);

            if (config != null && config.engine != null) StartEngine(config);
            else Debug.LogWarning("[Voice] VoiceConfig.engine 이 비어 있어 소리 없이 규칙만 동작합니다 — Assets/Data/Tuning/VoiceConfig 에 Assets/Data/Voice/VoiceEngineConfig 를 연결하세요");
        }

        void StartEngine(VoiceConfig c)
        {
            engineGo = new GameObject("VoiceEngine");

            // 릴레이: AddComponent 시점에 Awake 가 바로 돌아 포트를 연다 → 아래 engine.Init 이 VoiceRelayHost.ActivePort 로 접속한다
            if (c.hostRelay && TunnelSend == null)
            {
                var host = engineGo.AddComponent<EngineRelayHost>();
                host.port = c.relayPort;
                host.echoToSender = c.relayEcho;
            }

            engine = engineGo.AddComponent<Engine>();   // AudioSource 는 RequireComponent 로 같이 붙는다
            engine.initOnStart = false;
            engine.tunnelSend = TunnelSend;
            engine.wantedSlot = localSpeaker;            // 릴레이 슬롯 = 게임 슬롯 (Possess 로 바뀌면 LocalSpeaker setter 가 갱신)
            engine.useMicrophone = true;
            engine.enablePlayback = true;
            engine.applySettingsJson = false;            // 마이크 장치 등은 게임 설정(SettingsStore)에서 넘길 것
            engine.openMic = false;                      // 상시 채팅 모드는 안 씀 — V = 무전, 그냥 말하기 = 가까이 (아래)
            engine.proximityOpenMic = c.proximityVoice;
            engine.proximityHalfDuplex = c.proximityHalfDuplex;
            engine.markAsBotForDevMetrics = false;
            engine.collectUtterances = false;
            engine.llvcDebugRecord = false;

            // 보이스 체인저 — NaturalLanguage_project 씬의 Voice_Player 설정값 그대로
            engine.llvcEnabled = c.voiceChanger;
            engine.voiceMaskLibrary = c.masks;
            engine.vcEngine = Engine.VcEngine.Auto;     // GPU 변환 서버(Seed-VC)가 떠 있으면 그걸, 없으면 CPU(LLVC)
            engine.femaleMask = c.femaleMask;
            engine.maleMask = c.maleMask;
            engine.voiceGender = c.maleVoice ? Engine.VoiceGender.Male : Engine.VoiceGender.Female;
            engine.voiceMask = c.maleVoice ? c.maleMask : c.femaleMask;
            engine.llvcPitchMode = Engine.LlvcPitchMode.Auto;
            engine.llvcPitchShifter = Engine.LlvcPitchShifter.Psola;
            engine.llvcBuzzFilter = true;
            engine.llvcGate = true;
            engine.llvcGateDb = 10f;
            engine.llvcGateHoldMs = 240;
            engine.llvcGateLookaheadMs = 60;
            engine.gateNeedsVoice = true;
            engine.remoteGateLookaheadMs = 160;
            engine.llvcAlwaysRun = true;
            engine.voiceDspFormant = 1.18f;
            engine.seedVcPort = 27870;
            engine.seedVcExtraFrames = 25;
            engine.beatriceLibrary = c.randomVoicePerPlayer ? c.beatriceVoices : null;   // 목소리 id 는 AssignVoices 뒤에 들어간다
            engine.beatriceLatencyMs = c.beatriceLatencyMs;
            engine.autoLevelRms = HumanVoiceRms;         // 11/30: 사람 목소리를 봇 목소리만큼 크게 (자동 맞춤)
            engine.autoLevelMaxGain = HumanVoiceMaxGain;

            // 엔진 설정 복제본: 규칙은 게임 Policy 하나만 → 엔진 규칙은 전부 허용. 지연·릴레이 값은 게임 VoiceConfig 가 우선
            EngineConfig cfg = UnityEngine.Object.Instantiate(c.engine);
            cfg.cooldownSec = 0f;
            cfg.maxTransmitSec = 1e6f;
            cfg.quickChatMinGapSec = 0f;
            cfg.networkJitterMs = c.networkJitterMs;
            cfg.radioRelayMs = c.radioRelayMs;
            cfg.rmsThreshold = c.rmsThreshold;
            cfg.slotRetryMs = c.slotRetryMs;
            cfg.keepAliveMs = c.keepAliveMs;
            cfg.relayPort = c.relayPort;
            if (!string.IsNullOrEmpty(c.relayHost)) cfg.relayHost = c.relayHost;
            // 게임 설정(SettingsStore)의 settings.json 은 엔진과 같은 voice 항목을 쓴다 → 마이크 장치만 가져오고, 지연 값은 게임 VoiceConfig 가 우선
            string micDevice = cfg.micDevice;
            if (CTT.Voice.VoiceSettingsFile.ApplyTo(cfg)) micDevice = cfg.micDevice;
            cfg.micDevice = micDevice;
            cfg.networkJitterMs = c.networkJitterMs;
            if (Online) cfg.networkJitterMs = Mathf.Max(c.networkJitterMs, c.onlineJitterMs);
            cfg.radioRelayMs = c.radioRelayMs;

            if (c.debugHud) engineGo.AddComponent<CTT.Voice.VoiceDebugHud>();   // Awake 에서 engine 을 찾으므로 engine 다음에 붙인다
            engine.Init(cfg);                            // 엔진은 안에서 또 복제해 쓰므로 이 복제본은 버린다
            UnityEngine.Object.Destroy(cfg);
            engine.SetPanDepth(c.proximityPanDepth);
            engine.QuickChat.OnReceive += OnEngineQuickChat;
            engine.RawFrameCaptured += OnRawFrame;
            engine.TransmitStateChanged += OnEngineTransmit;
        }

        public bool BeginTransmit(out string reason)
        {
            if (!Policy.CanTransmit(LocalSpeaker, now, out reason)) return false;
            if (engine != null && !engine.BeginTransmit())
            {
                reason = Describe(engine.LastDeny);
                return false;
            }
            Policy.OnTransmitBegin(LocalSpeaker, now);
            if (TransmitStarted != null) TransmitStarted(LocalSpeaker);
            return true;
        }

        public void EndTransmit() { End(false); }

        void End(bool auto)
        {
            if (!Policy.IsTransmitting(LocalSpeaker)) return;
            if (engine != null && engine.IsTransmitting && !engine.TransmitIsProximity) engine.EndTransmit();   // 무전만 닫는다
            Policy.OnTransmitEnd(LocalSpeaker, now);
            if (TransmitEnded != null) TransmitEnded(LocalSpeaker, auto);
        }

        public bool SendQuickChat(int presetId, out string reason)
        {
            if (!quickChat.Send(LocalSpeaker, presetId, now, out reason)) return false;   // 규칙 판정 + 내 화면에 즉시 표시
            if (engine != null && engine.Connected) engine.SendQuickChat((byte)presetId);  // 다른 사람에게 (4 byte aux 패킷)
            return true;
        }

        public void Tick(double time)
        {
            now = time;
            ApplyAudible();
            if (Policy.IsTransmitting(LocalSpeaker))
            {
                if (Policy.ShouldAutoEnd(LocalSpeaker, now)) End(true);          // VOI-107 1회 송신 제한
                else if (engine != null && (!engine.IsTransmitting || engine.TransmitIsProximity)) End(false);   // 엔진이 먼저 닫음 (릴레이 끊김 등)
            }
            ReadReceiving();
        }

        // ── 들을 슬롯: 무전 = 같은 편만 / 가까이 = 거리·방향 ──
        const int Slots = CTT.Voice.VoicePacket.MaxSlots;
        Func<int, bool> audible;
        VoiceSpatialFn spatial;
        readonly float[] nearGain = new float[16];
        readonly bool[] radioHeard = new bool[16];
        public void SetAudibleFilter(Func<int, bool> filter) { audible = filter; }
        /// <summary>진단용 (11/25): 이 PC 에서 그 슬롯 가까이 말이 들리는 크기 (0 = 안 들림) · 지금 그 슬롯 소리가 재생 중인가 · 지금 쓰는 변조 엔진</summary>
        public float NearGainOf(int slot) { return slot >= 0 && slot < nearGain.Length ? nearGain[slot] : 0f; }
        public bool SpeakerActive(int slot) { return engine != null && engine.IsSpeakerActive(slot); }
        public string ChangerEngine { get { return engine != null ? engine.ActiveEngine : ""; } }
        public void SetSpatial(VoiceSpatialFn fn) { spatial = fn; }

        void ApplyAudible()
        {
            if (engine == null) return;
            var c = Config;
            for (int s = 0; s < Slots; s++)
            {
                if (s == engine.Slot)   // 되돌아온 내 목소리(echo): 무전이든 가까이 말이든 내 귀로 다시 안 나온다 (11/24)
                {
                    nearGain[s] = 0f; radioHeard[s] = false;
                    engine.SetSpeakerMix(s, 0f, 0f, 0f, false);
                    continue;
                }
                int gs = MapSlot(s);
                bool team = audible == null || audible(gs);
                Vector3 rel; bool sameTeam;
                if (spatial == null || c == null || !spatial(gs, out rel, out sameTeam))
                {
                    nearGain[s] = 1f; radioHeard[s] = team;
                    engine.SetSpeakerMix(s, 1f, 0f, team ? 1f : 0f, false);
                    continue;
                }
                team = sameTeam;
                float dist = rel.magnitude;
                float near = c.NearGain(dist), pan = 0f;
                var flat = new Vector2(rel.x, rel.z);
                if (flat.magnitude > 0.3f)
                {
                    Vector2 dir = flat.normalized;
                    pan = dir.x * Mathf.Clamp01(dist / Mathf.Max(0.5f, c.proximityFullDist));   // 아주 가까우면 방향감을 줄인다
                    if (dir.y < 0f) near *= Mathf.Lerp(1f, c.proximityBehindGain, -dir.y);    // 등 뒤
                }
                // 무전: 같은 편이 바로 옆이면 무전기 소리 대신 그 사람 목소리 / 상대 편은 가까이 있을 때만 그 사람 목소리
                bool radioDirect = team ? dist <= c.radioDirectDist : (c.radioHeardNearby && near > 0f);
                nearGain[s] = near; radioHeard[s] = team && !radioDirect;
                engine.SetSpeakerMix(s, near, pan, team ? 1f : 0f, radioDirect);
            }
        }

        /// <summary>IsReceiving = 무전기로 들리는 중 (echo 모드에서는 되돌아온 내 무전도), HearingNearby = 가까이 말이 들리는 중</summary>
        void ReadReceiving()
        {
            bool radio = false, near = false;
            if (engine != null)
                for (int s = 0; s < Slots; s++)
                {
                    if (!engine.IsSpeakerActive(s)) continue;
                    if (engine.IsSpeakerProximity(s)) { if (nearGain[s] > 0.05f) near = true; }
                    else if (radioHeard[s]) radio = true;
                }
            IsReceiving = radio;
            HearingNearby = near;
        }

        // ── 가까이(대면) 말 ──
        public bool TalkingNearby { get { return engine != null && engine.TransmitIsProximity; } }
        /// <summary>11/28: 이 PC 사람이 지금 말하는 중 (송신 중이거나 마이크에 말소리가 있음). 봇이 미리 만드는 목소리(CPU)를 이 동안 미뤄 내 목소리 변환이 밀리지 않게</summary>
        public bool LocalSpeaking { get { return engine != null && (engine.IsTransmitting || engine.LlvcGateOpen); } }
        public bool HearingNearby { get; private set; }
        public float MicLevel { get { return engine != null && engine.Mic != null ? engine.Mic.Level : 0f; } }
        float micGain = 1f;
        public float MicGain
        {
            get { return micGain; }
            set { micGain = Mathf.Clamp(value, 0f, 3f); if (engine != null && engine.Mic != null) engine.Mic.Gain = micGain; }
        }
        public bool NearbyMuted
        {
            get { return engine != null && engine.ProximityMuted; }
            set
            {
                if (engine == null) return;
                engine.ProximityMuted = value;
                if (value && engine.TransmitIsProximity) engine.EndTransmit();
            }
        }

        /// <summary>11/30: 사람 목소리 자동 크기 맞춤의 목표 (변환을 마친 말소리 프레임 RMS 의 위쪽). 봇 목소리를 같은 방법으로 잰 값에 맞췄다. 0 = 끔</summary>
        public static float HumanVoiceRms = 0.30f;
        public static float HumanVoiceMaxGain = 8f;   // 에디터 시험: 봇과 같은 크기의 입력이면 약 3.3배가 걸린다 (봇은 고정 3배). 마이크가 작은 사람은 여기까지 키운다

        // ── 봇 귀용 원래 목소리 ──
        public event Action<float[], bool> LocalRawUtterance;
        bool rawNear;   // 지금 모으는 덩어리가 가까이 말인가
        const int RawPreFrames = 15, RawPostFrames = 10;   // 20ms 프레임: 앞 0.3초(V 누르기 직전), 뒤 0.2초(떼고 나서 말꼬리)
        readonly System.Collections.Generic.Queue<float[]> rawPre = new System.Collections.Generic.Queue<float[]>();
        System.Collections.Generic.List<float> rawBuf;
        int rawPost = -1;

        // 11/26: 가까이 말은 송신이 닫힐 때까지(말이 끝나고 0.7초 + 보이스 체인저 지연 + 0.2초 ≈ 1초) 기다렸다가 봇 귀에 넘겨서 대답이 늦었다.
        //   → 원래 목소리가 EarlyQuietFrames(0.4초, 게이트 유지 0.24초 뒤) 동안 조용하면 송신이 닫히기 전에 먼저 넘긴다 (사람 귀로 가는 송신은 그대로).
        //   그 뒤 송신이 아직 열려 있는데 다시 말하기 시작하면 새 덩어리로 모은다. 무전(V)은 버튼을 뗄 때까지 그대로.
        // 11/30: '조용함'을 말/쉼 판단(게이트)만으로 보면, 같은 방에서 여럿이 얘기할 때 계속 '말하는 중'이라 덩어리가 5~43초가 됐다 (빌드 시험 로그)
        //   → 내 최근 말소리 크기에 견줘 작아진 것도 조용한 것으로 본다 (EarCutter). 말이 끝나고 약 0.45초면 넘긴다 (예전: 조용한 방 0.64초, 시끄러운 방은 수 초~수십 초)
        readonly CTT.Voice.EarCutter rawCut = new CTT.Voice.EarCutter();
        const int RawNearMaxSamples = 16000 * 12;   // 가까이 말 한 덩어리 최대 12초 (넘으면 넘기고 이어서 새 덩어리)
        bool rawEarly;

        void OnRawFrame(float[] frame, uint counter)
        {
            if (LocalRawUtterance == null) return;
            var copy = (float[])frame.Clone();
            // 말소리 크기 추적은 덩어리 밖에서도 이어 간다 (다음 덩어리가 '최근 내 말소리 크기'를 알고 시작하게)
            bool loud = rawCut.Push(CTT.Voice.EarCutter.Rms(copy, copy.Length), engine != null && engine.LlvcGateOpen);
            if (rawBuf != null)
            {
                rawBuf.AddRange(copy);
                if (rawPost > 0 && --rawPost == 0) { FlushRaw(); return; }
                if (rawNear && rawPost < 0 && engine != null && (rawCut.ShouldCut || rawBuf.Count >= RawNearMaxSamples))
                {
                    FlushRaw(); rawEarly = true;
                }
                return;
            }
            if (rawEarly && engine != null && engine.IsTransmitting && loud)
            {
                // 먼저 넘긴 뒤, 송신이 닫히기 전에 다시 말을 이어 감 → 새 한 마디
                rawBuf = new System.Collections.Generic.List<float>(16000 * 9);
                foreach (var f in rawPre) rawBuf.AddRange(f);
                rawPre.Clear();
                rawBuf.AddRange(copy);
                rawPost = -1; rawEarly = false;
                rawCut.Begin();
                return;
            }
            rawPre.Enqueue(copy);
            while (rawPre.Count > RawPreFrames) rawPre.Dequeue();
        }

        void OnEngineTransmit(bool on)
        {
            rawEarly = false;
            if (on)
            {
                rawCut.Begin();
                if (rawBuf != null) FlushRaw();   // 말꼬리 받는 중에 다시 누른 경우 (가까이 → 무전으로 바뀐 경우 포함)
                rawNear = engine != null && engine.LastTransmitProximity;
                rawBuf = new System.Collections.Generic.List<float>(16000 * 9);
                foreach (var f in rawPre) rawBuf.AddRange(f);
                rawPre.Clear();
                rawPost = -1;
            }
            else if (rawBuf != null) rawPost = RawPostFrames;
        }

        void FlushRaw()
        {
            var pcm = rawBuf.ToArray();
            rawBuf = null; rawPost = -1;
            if (pcm.Length >= 16000 / 4 && LocalRawUtterance != null) LocalRawUtterance(pcm, rawNear);   // 0.25초 미만은 버림
        }

        void OnEngineQuickChat(int relaySlot, int presetId, bool self)
        {
            if (self) return;                                           // 내 것은 Send 에서 이미 표시했다
            if (engine != null && relaySlot == engine.Slot) return;     // 릴레이 echo 로 되돌아온 내 것
            quickChat.ReceiveRemote(MapSlot(relaySlot), presetId);
        }

        /// <summary>릴레이 슬롯 → 게임 슬롯. 지금은 같다고 본다 (다음 단계: Join 때 게임 슬롯을 요청하도록 릴레이 수정).</summary>
        int MapSlot(int relaySlot) { return relaySlot; }

        static string Describe(DenyReason r)
        {
            switch (r)
            {
                case DenyReason.NotInitialized: return "음성 엔진이 아직 준비되지 않았습니다";
                case DenyReason.NotConnected: return "음성 서버에 연결 중입니다";
                case DenyReason.Busy: return "다른 송신이 진행 중입니다";
                case DenyReason.AlreadyTransmitting: return "이미 송신 중입니다";
                default: return "지금은 송신할 수 없습니다 (" + r + ")";
            }
        }

        public void Shutdown()
        {
            if (engine != null)
            {
                if (engine.QuickChat != null) engine.QuickChat.OnReceive -= OnEngineQuickChat;
                engine.RawFrameCaptured -= OnRawFrame;
                engine.TransmitStateChanged -= OnEngineTransmit;
                engine.Shutdown();
                engine = null;
            }
            if (engineGo != null)
            {
                UnityEngine.Object.Destroy(engineGo);
                engineGo = null;
            }
        }
    }
}
