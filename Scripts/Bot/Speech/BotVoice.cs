using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using CatchTheThief.Bot.Decide;
using CatchTheThief.Game.Application;
using CatchTheThief.Game.Data;
using CatchTheThief.Game.Domain;
using CatchTheThief.Game.Input;
using IVoiceSystem = CatchTheThief.Voice.Facade.IVoiceSystem;
using CatchTheThief.Voice.Policy;
using CTT.Bot.Speech;
using CTT.Voice;
using UnityEngine;
using Debug = UnityEngine.Debug;
using GameVoiceConfig = CatchTheThief.Voice.VoiceConfig;

namespace CatchTheThief.Bot.Speech
{
    /// <summary>
    /// 봇의 귀와 입 (BOT-206~210, BOT-217). 봇 캐릭터 아래 "VoiceEngine_BotN" 오브젝트에 붙는다.
    ///
    ///   귀: 사람 한 마디는 봇마다 한 번씩 들어온다 → 처음 받은 봇만 ASR(받아쓰기)하고, 결과는 모든 봇의 "최근 무전"에 들어간다
    ///   생각: SpeechAI 서버 /reply — 페르소나 카드 + 기억 검색(RAG) + 가디언 → radio / quickchat / silent
    ///   입: TTS → RadioInjector 가 사람 마이크와 같은 20ms 프레임으로 무전에 주입 → 같은 보이스 체인저·같은 릴레이
    ///   먼저 말하기: 게임 알림(NotificationBus) + 자기 관찰(경찰 발견·장물·체포·추적) + 행동 AI 의 Report() → /reply(들은 말 없이)
    ///   말한 대로 움직이기(임시): "은행으로 와" → 같은 편 대답 봇의 BotContext.PreferredZone (행동 AI 코드는 안 건드림)
    ///
    /// 규칙(쿨다운·1회 8초)은 사람과 같은 게임 Policy(MatchManager.Voice.Policy) 를 통과한다 — 봇 전용 규칙 없음.
    /// 사람 한 명이 말하면 봇 한 명만 대답한다: 이름을 부르면 그 봇 → 방금 대화하던 봇(20초) → 같은 편 중 하나.
    /// 이 PC 사람의 말은 보이스 체인저를 거치기 전 원래 목소리로 받아쓴다 (가면 소리는 받아쓰기가 자주 틀림, 11/13).
    /// 대면(가까이) 말 (11/14): 사람이 V 없이 말하면 들리는 거리 안의 봇만 듣는다 → 같은 편 중 바라보는 봇 → 이름 → 이어서 → 혼자 있거나 가까운 봇.
    ///   대답도 가까이로 (쿨다운 없음). 무전으로 들은 말은 무전으로 대답 (말한 사람이 바로 옆이면 가까이로). 먼저 말하기는 같은 편 사람이 가까우면 가까이로.
    /// SpeechAI 서버(127.0.0.1:8765)는 SpeechServerLauncher 가 알아서 켠다 (VoiceConfig.autoStartSpeechServer). 켜지는 동안·연결이 안 되면 퀵챗으로만 반응한다.
    /// </summary>
    public class BotVoice : MonoBehaviour
    {
        public static readonly List<BotVoice> All = new List<BotVoice>();
        static string matchId;

        // ── 공유 귀: 같은 발화가 봇 수만큼 들어온다 → 처음 받은 봇만 받아쓴다 ──
        struct Utter { public int speaker; public int len; public float at; }
        static readonly List<Utter> recentUtter = new List<Utter>();
        struct RadioLine { public string text; public float at; public bool thiefSide; public int slot; public string to; public bool near; public Vector3 pos; }   // to = 이 말을 들은(대답할) 봇 이름, near = 가까이 말(pos 에서)
        static readonly List<RadioLine> radioLog = new List<RadioLine>();   // 최근 무전 (편·슬롯 표시. 상황에는 같은 편 것만 "나/동료"로)

        // ── 팀원 패널(U)이 읽는 공개 정보 (11/18) ──
        /// <summary>마지막으로 알아들은 지시 ("\"예린아 이리 와\" → 이리 와 · 예린")</summary>
        public static string LastOrder { get; private set; }
        public static float LastOrderAt { get; private set; } = -999f;   // realtimeSinceStartup

        /// <summary>그 슬롯이 마지막으로 한 말 (무전·가까이 둘 다). 없으면 false</summary>
        public static bool LastLine(int slot, out string text, out float ago, out bool nearLine)
        {
            for (int i = radioLog.Count - 1; i >= 0; i--)
                if (radioLog[i].slot == slot) { text = radioLog[i].text; ago = Time.realtimeSinceStartup - radioLog[i].at; nearLine = radioLog[i].near; return true; }
            text = null; ago = 0f; nearLine = false;
            return false;
        }

        /// <summary>지금 말 상태: "말하는 중" / "대답 생각 중" / "먼저 말할까 생각 중" / ""</summary>
        public string SpeechState
        {
            get
            {
                if (injector != null && injector.IsInjecting) return "말하는 중";
                if (busy) return proactiveThinking ? "먼저 말할까 생각 중" : "대답 생각 중";
                return "";
            }
        }

        // ── 대화 상대: 사람마다 마지막으로 대답한 봇이 20초 동안 이어서 대답 ──
        struct Partner { public BotVoice bot; public float until; }
        static readonly Dictionary<int, Partner> partners = new Dictionary<int, Partner>();
        // 12/1: 이 사람이 방금(30초 안) 이름·번호로 콕 집어 부른 봇 — "3번아" → "왜?" 다음에 이어서 한 말은 쳐다보지 않고 해도 그 봇한테 한 지시로 본다
        static readonly Dictionary<int, Partner> called = new Dictionary<int, Partner>();
        const float PartnerKeepSec = 20f;

        // ── 이 PC 사람의 원래 목소리로 듣기 ──
        static IVoiceSystem subscribedVoice;
        static bool rawEar;   // 원래 목소리 경로가 붙었으면, 그 사람의 무전(가면) 소리는 받아쓰지 않는다
        /// <summary>대화 시험 도구가 켠다: 가면 소리도 따로 받아써서 HeardMasked 로 (비교용, 대답은 안 함)</summary>
        public static bool CompareMaskedAsr;
        public static event Action<string, long> HeardRaw;      // (받아쓴 말, ASR ms) — 원래 목소리
        /// <summary>방금 HeardRaw 로 넘긴 말이 가까이 말이었나 (대화 시험 기록용)</summary>
        public static bool LastHeardNear;
        const float LookAngle = 35f, LookDist = 10f, AloneDist = 8f, NearTalkDist = 10f;   // 바라보는 봇 / 혼자 있는 봇 / 먼저 말하기를 가까이로 할 거리
        const float NearestTalkDist = 6f, GlanceDist = 6f;   // 누구한테 한 말인지 몰라도 이 안의 제일 가까운 봇이 대답 / 옆에서 말소리가 나면 흘끗 보는 거리
        const float AttendThinkSec = 9f, TalkLingerSec = 4f, LookReqLingerSec = 10f;   // 대답 만드는 동안 / 대답 뒤 더 기다리는 시간 / "나 좀 봐" 뒤
        public static event Action<string, long> HeardMasked;   // 가면 소리 받아쓰기 (비교용)
        public static event Action<string> NoReply;             // 아무도 대답 안 한 이유

        // ── 진단 (11/18): 마지막으로 들은 사람 말과 결과 — 봇 음성 HUD 맨 위에. 대답 안 한 이유는 콘솔에도 꼭 남긴다 ──
        static string lastMine = "", lastResult = "";
        static void Skip(string why)
        {
            lastResult = "<color=#f88>대답 안 함 — " + why + "</color>";
            Debug.Log("[BotVoice] 대답 안 함: " + why);
            var h = NoReply; if (h != null) h(why);
        }
        public static event Action<ReplyInfo> Replied;
        public struct ReplyInfo { public string persona, role, say, action, why; public long asrMs, llmMs, totalMs; public bool canned, spoke; }

        // ── SpeechAI 서버 상태 ──
        const float ServerRetrySec = 20f;
        static float serverDownUntil = -1f;
        static bool serverWarned;
        static bool autoStart;
        static string serverDir = "";
        /// <summary>서버를 부르면 안 되는 때: 켜는 중이거나, 방금 연결이 안 됐거나</summary>
        public static bool ServerDown { get { return SpeechServerLauncher.Waiting || Time.realtimeSinceStartup < serverDownUntil; } }

        // ── 먼저 말하기 ──
        static INotificationBus subscribedBus;
        static float lastProactiveAt = -999f;
        static float lastHumanSpeechAt = -999f;
        float myProactiveAt = -999f;
        float nextObserveAt;
        string lastActivity = "";
        int lastCops = -1, lastLoot = -1, lastTarget = -1;
        PlayerCondition lastCond = PlayerCondition.Normal;

        [Header("필러 (듣자마자 '어...' 로 먼저 입 열기)")]
        public bool useFiller = true;
        public string[] fillerLines = { "어...", "음...", "잠깐만...", "아 그게..." };
        [Range(0f, 1f)] public float fillerChance = 0.35f;
        [Tooltip("본론이 오기 몇 초 전에 필러를 열지 (TTS 평균 시간 기준)")] public float fillerLeadSec = 2.5f;
        [Tooltip("필러 뒤 본론을 기다리는 최대 시간(초). 넘으면 송신을 닫는다")] public float maxWaitSec = 6f;

        [Header("먼저 말하기 (알림·자기 관찰 → 한마디)")]
        [Tooltip("봇 전체에서 먼저 말하기 사이 최소 간격(초). 사람은 대부분 조용하다 (11/25 v2: 20 → 15)")] public float proactiveGapSec = 15f;
        [Tooltip("한 봇이 먼저 말하기 사이 최소 간격(초) (11/25 v2: 45 → 35)")] public float proactivePerBotGapSec = 35f;
        [Tooltip("사람이 말한 뒤 이 시간(초) 동안은 먼저 말하지 않는다 (대답에 끼어들지 않게)")] public float quietAfterHumanSec = 20f;
        [Tooltip("대답할 봇이 무전 쿨다운 중이면 끝날 때까지 이만큼(초) 기다렸다가 말한다")] public float maxCooldownWaitSec = 12f;

        PlayerController body;
        BotClient bot;
        GameVoiceConfig cfg;
        VoiceSystem engine;
        RadioInjector injector;
        AsrClient asr;
        TtsClient tts;
        DialogueGenerator llm;

        readonly List<string> history = new List<string>();
        readonly List<Filler> fillers = new List<Filler>();
        struct Filler { public float[] pcm; public int rate; }
        int fillerGen;
        bool fillersLoading;
        float ttsAvgSec = 3f;
        bool busy;
        string l1 = "", l2 = "", l3 = "";

        public int Slot { get { return body != null && body.State != null ? body.State.slot : -1; } }
        public string Persona { get { return llm != null ? llm.PersonaName : ""; } }
        public bool Connected { get { return engine != null && engine.Connected; } }
        /// <summary>사람이 이 몸을 잡고 있지 않고(IsLocal 아님), 봇 자리일 때만 듣고 말한다</summary>
        public bool Active { get { return body != null && !body.IsLocal && body.State != null && body.State.isBot; } }

        static IVoiceChannelPolicy Policy { get { var m = MatchManager.Instance; return m != null && m.Voice != null ? m.Voice.Policy : null; } }
        static double Now { get { var m = MatchManager.Instance; return m != null && m.Voice != null ? m.Voice.Now : Time.timeAsDouble; } }

        /// <summary>슬롯으로 봇 음성 찾기 (행동 AI 에서 Report 할 때)</summary>
        public static BotVoice For(int slot) { foreach (var b in All) if (b.Slot == slot) return b; return null; }

        public static BotVoice Attach(PlayerController pc, BotClient bot, GameVoiceConfig cfg)
        {
            var existing = pc.GetComponentInChildren<BotVoice>();
            if (existing != null) return existing;
            var go = new GameObject("VoiceEngine_Bot" + pc.State.slot);
            go.transform.SetParent(pc.transform, false);
            var bv = go.AddComponent<BotVoice>();
            bv.Init(pc, bot, cfg);
            return bv;
        }

        /// <summary>캐릭터 외형의 성별과 같은 페르소나를 고른다 (11/25) — 아직 안 쓴 것부터 (봇 4명이면 민수·지훈·수아·예린 중에서), 다 썼으면 같은 성별을 한 번 더.
        /// 봇 외형은 MatchManager 가 같은 성별 둘까지만 주므로(MaxBotsPerLookGender) 봇이 넷 이하면 이름이 겹치지 않는다.</summary>
        static string PickPersona(int slot, bool female)
        {
            foreach (var id in DialogueGenerator.Personas)
            {
                if (DialogueGenerator.IsFemale(id) != female) continue;
                bool used = false;
                foreach (var b in All) if (b.llm != null && b.llm.personaId == id) { used = true; break; }
                if (!used) return id;
            }
            foreach (var id in DialogueGenerator.Personas)
                if (DialogueGenerator.IsFemale(id) == female) return id;
            return DialogueGenerator.Personas[slot % DialogueGenerator.Personas.Length];
        }

        void Init(PlayerController pc, BotClient bot, GameVoiceConfig cfg)
        {
            body = pc; this.bot = bot; this.cfg = cfg;
            int slot = pc.State.slot;
            if (string.IsNullOrEmpty(matchId)) matchId = DateTime.Now.ToString("yyyyMMdd_HHmmss");

            string persona = PickPersona(slot, CatchTheThief.Game.Shared.CharacterLooks.IsFemale(pc.LookName));
            bool female = DialogueGenerator.IsFemale(persona);

            // ── 귀·입 공용 음성 엔진 (NaturalLanguage_project 씬의 Voice_Bot 설정값) ──
            engine = gameObject.AddComponent<VoiceSystem>();
            engine.initOnStart = false;
            engine.useMicrophone = false;
            engine.enablePlayback = false;
            engine.collectUtterances = true;      // 받은 무전을 한 마디씩 모아 UtteranceReceived 로
            engine.applySettingsJson = false;
            engine.markAsBotForDevMetrics = false;  // 패킷에 봇 표시를 남기지 않는다 (판별 단서 금지)
            engine.openMic = false;
            engine.wantedSlot = slot;             // 릴레이 슬롯 = 게임 슬롯
            engine.skipSkin = true;
            engine.llvcEnabled = cfg.voiceChanger;
            engine.voiceMaskLibrary = cfg.masks;
            engine.vcEngine = VoiceSystem.VcEngine.Auto;
            engine.femaleMask = cfg.femaleMask;
            engine.maleMask = cfg.maleMask;
            engine.voiceGender = female ? VoiceSystem.VoiceGender.Female : VoiceSystem.VoiceGender.Male;
            engine.voiceMask = female ? cfg.femaleMask : cfg.maleMask;
            engine.llvcPitchMode = VoiceSystem.LlvcPitchMode.Auto;
            engine.llvcPitchShifter = VoiceSystem.LlvcPitchShifter.Psola;
            engine.llvcBuzzFilter = true;
            engine.llvcGate = true;
            engine.llvcGateDb = 10f;
            engine.llvcGateHoldMs = 240;
            engine.llvcGateLookaheadMs = 60;
            engine.gateNeedsVoice = true;
            engine.remoteGateLookaheadMs = 160;
            engine.llvcAlwaysRun = true;
            engine.seedVcPort = 27870;
            engine.seedVcExtraFrames = 10;
            // 게임 시작 때 슬롯마다 무작위로 나눈 가면 목소리. 봇은 성별이 다르면 맞는 가면과 바꿔 받는다. 배정이 없으면 위의 여/남 설정 그대로
            var match = MatchManager.Instance;
            string dealt = match != null && match.Voice != null ? match.Voice.ClaimVoice(slot, female) : "";   // 봇 성별(페르소나)에 맞는 가면
            engine.beatriceLibrary = cfg.randomVoicePerPlayer ? cfg.beatriceVoices : null;
            engine.beatriceVoice = dealt;
            // 11/26: 봇 말은 미리 만든 소리라 조금 늦게 나와도 된다 → 변조 버퍼를 넉넉히 (CPU 가 바쁠 때 말 중간이 비거나 끝이 잘리던 것 줄이기)
            engine.beatriceLatencyMs = Mathf.Max(cfg.beatriceLatencyMs, 180);
            engine.outputGain = botVoiceGain;   // 11/26: 봇 목소리를 더 크게 (변환 뒤에 곱한다 — 변조 모델은 들어온 크기를 다시 맞춰 버려서 앞에서 키우는 건 한계가 있다)
            engine.llvcUserF0Guess = female ? 210f : 120f;   // 합성 음성의 음높이를 재기 전 추정값 (0.5초 말하면 실제 값으로)

            CTT.Voice.VoiceConfig ecfg = Instantiate(cfg.engine);
            ecfg.cooldownSec = 0f; ecfg.maxTransmitSec = 1e6f; ecfg.quickChatMinGapSec = 0f;   // 규칙은 게임 Policy 하나만
            ecfg.networkJitterMs = cfg.networkJitterMs;
            ecfg.radioRelayMs = cfg.radioRelayMs;
            ecfg.slotRetryMs = cfg.slotRetryMs;
            ecfg.keepAliveMs = cfg.keepAliveMs;
            ecfg.relayPort = cfg.relayPort;
            if (!string.IsNullOrEmpty(cfg.relayHost)) ecfg.relayHost = cfg.relayHost;
            engine.Init(ecfg);
            engine.PrewarmChanger();   // 11/26: 가면 모델을 첫 말 전에 미리 불러 둔다 (첫 마디 앞부분이 무음으로 빠지던 것)
            Destroy(ecfg);

            // ── 입: 무전 주입기 + 서버 클라이언트 ──
            injector = gameObject.AddComponent<RadioInjector>();   // Start 에서 엔진의 프레임 공급원이 된다
            asr = gameObject.AddComponent<AsrClient>();
            tts = gameObject.AddComponent<TtsClient>();
            llm = gameObject.AddComponent<DialogueGenerator>();
            llm.mode = SpeechMode.ToBe;
            llm.personaId = persona;
            llm.matchId = matchId;
            tts.personaId = persona;

            engine.UtteranceHeard += OnHeard;
            injector.InjectStateChanged += OnInjectState;
            All.Add(this);
            EnsureSubscribed();
            if (cfg.debugHud) ConversationTestPanel.Ensure();   // F7 혼자 하는 대화 시험

            // SpeechAI 서버: 꺼져 있으면 켠다. 다 켜지면 OnServerReady → 필러 준비
            SpeechBackend.InGame = cfg.speechInGame;   // 게임 안에서 돌릴지(기본) / 파이썬 서버를 쓸지
            InGameAsr.AllowCloud = cfg.speechCloudAsr;
            autoStart = cfg.autoStartSpeechServer || SpeechBackend.InGame; serverDir = cfg.speechServerDir;
            SpeechServerLauncher.Ready -= OnServerReady;
            SpeechServerLauncher.Ready += OnServerReady;
            if (autoStart) SpeechServerLauncher.EnsureRunning(serverDir);
            l1 = "필러 음성 준비 중…";
            StartCoroutine(PrepareFillers());
            Debug.Log($"[BotVoice] 슬롯 {slot} ← {llm.ModeLabel}, 목소리 {(dealt != "" ? "가면 " + dealt : (female ? "여" : "남") + " (" + engine.voiceMask + ")")}");
        }

        void OnDestroy()
        {
            All.Remove(this);
            if (engine != null) engine.UtteranceHeard -= OnHeard;
            if (injector != null) injector.InjectStateChanged -= OnInjectState;
            if (All.Count == 0)
            {
                if (subscribedBus != null) subscribedBus.Noticed -= OnNotice;
                if (subscribedVoice != null) subscribedVoice.LocalRawUtterance -= OnLocalRaw;
                if (ffSubscribed) { CatchTheThief.Game.Items.FriendlyFire.Attempted -= OnFriendlyFire; ffSubscribed = false; }
                SpeechServerLauncher.Ready -= OnServerReady;
                subscribedBus = null; subscribedVoice = null; rawEar = false; matchId = null;
                partners.Clear();
                recentUtter.Clear(); radioLog.Clear();
            }
        }

        void Update()
        {
            // VOI-107 1회 송신 제한 — 봇도 같은 규칙. 엔진이 송신을 닫으면 RadioInjector 가 알아서 멈춘다
            var p = Policy;
            if (p != null && injector != null && injector.IsInjecting && !injector.LastProximity && p.ShouldAutoEnd(Slot, Now)) engine.EndTransmit();

            EnsureSubscribed();
            if (Active && Time.time >= nextObserveAt) { nextObserveAt = Time.time + 0.5f; Observe(); }
        }

        /// <summary>봇 송신 시작/끝을 게임 Policy 에 알린다 → 사람과 같은 쿨다운이 걸린다</summary>
        void OnInjectState(bool on)
        {
            var p = Policy;
            if (p == null || (injector != null && injector.LastProximity)) return;   // 가까이 말은 무전 규칙과 상관없음
            if (on) p.OnTransmitBegin(Slot, Now);
            else p.OnTransmitEnd(Slot, Now);
        }

        // ── 필러를 미리 합성해 둔다 (쓸 때 지연 0). 페르소나 목소리와 같아야 티가 안 난다 ──
        IEnumerator PrepareFillers()
        {
            if (SpeechServerLauncher.Waiting) { l1 = SpeechServerLauncher.Status + " — 켜지면 필러 준비"; yield break; }
            if (fillersLoading) yield break;
            fillersLoading = true;
            try
            {
                int gen = ++fillerGen;
                fillers.Clear();
                foreach (var line in fillerLines)
                {
                    string err = null;
                    yield return tts.Synthesize(line, (p, sr, ms) => { if (gen == fillerGen) fillers.Add(new Filler { pcm = p, rate = sr }); }, e => err = e);
                    if (err != null) { l1 = SpeechBackend.InGame ? "필러 합성 실패 — " + Short(err) : "필러 합성 실패 — SpeechAI 서버 없음? 퀵챗으로만 반응"; MarkServerDown("TTS", err); yield break; }
                    if (gen != fillerGen) yield break;
                }
                ServerUp();
                l1 = $"대기 중 — 필러 {fillers.Count}개 준비";
                // 지시 바로 대답(11/25 v2)도 미리 만들어 둔다 → 처음 쓸 때도 기다림 없이 나온다 (10자 이하는 TTS 가 디스크에 저장)
                foreach (var set in new[] { AckWait, AckCome, AckFollow, AckGo, AckCancel, AckWatch, AckHide, AckRescue, AckScatter, ErrandYes, ErrandNo, Closers, RadioOk, SayGreet, SayThanks, SayPraise, SaySorry, SayConfirm,
                                            AckDodge, AckSteal, AckGuard, AckDeposit, AckNoLoot, AckNoMoney, AckNoMoneyYouBuy, AckNoMoneySave, AckBuyLater, AckBuyAfterDeposit, AckChase, AckWho, AckNoInmate, CarWarn, AckBanSteal, AckBanStop, AckUnban, YieldLines, AskLines, GiveUpLines, ThanksTakeLines, BusyLines, YieldAck })
                    foreach (var line in set)
                    {
                        if (gen != fillerGen) yield break;
                        yield return tts.Synthesize(line, (p, sr, ms) => { }, e => { }, true);   // 미리 — 대답이 기다리면 양보
                    }
            }
            finally { fillersLoading = false; }
        }

        // ═════════════════════════ 입: 직접 말하기 / 먼저 말하기 ═════════════════════════

        /// <summary>정해진 문장을 그대로 말하기 (시험용). 예) BotVoice.All[0].Say("은행 쪽에 경찰 있어")</summary>
        public void Say(string text, bool near = false)
        {
            if (!Active || busy || string.IsNullOrWhiteSpace(text)) return;
            StartCoroutine(SayRoutine(text, near));
        }

        IEnumerator SayRoutine(string text, bool near)
        {
            busy = true;
            try
            {
                string deny;
                var pol = Policy;
                if (!near && pol != null && !pol.CanTransmit(Slot, Now, out deny)) { l3 = "송신 불가: " + deny; yield break; }
                var sw = Stopwatch.StartNew();
                float[] pcm = null; int rate = 0; string err = null;
                l2 = $"[{llm.PersonaName}] 그대로 말하기 \"{text}\""; l3 = "TTS 중…";
                yield return tts.Synthesize(text, (p, sr, ms) => { pcm = p; rate = sr; }, e => err = e);
                if (err != null) { l3 = "TTS 실패: " + Short(err); MarkServerDown("TTS", err); Debug.LogWarning("[BotVoice] " + l3); yield break; }
                DenyReason reason; float remain;
                bool ok = injector.Inject(pcm, rate, out reason, out remain, near);
                l3 = ok ? $"{(near ? "가까이" : "무전")} 송신  TTS {sw.ElapsedMilliseconds}ms, {pcm.Length / (float)rate:0.0}초" : "송신 거부: " + reason;
                if (ok) Remember(text, near);
                Debug.Log("[BotVoice] " + l3);
            }
            finally { busy = false; }
        }

        /// <summary>
        /// 행동 AI 가 부르는 입구: 봇이 한 일·본 것을 한 줄로 알려 주면, 말할지/퀵챗/조용히를 서버가 정한다.
        /// 간격(전체 6초, 봇마다 15초)·쿨다운에 걸리면 그냥 넘어간다.
        /// 예) BotVoice.For(slot)?.Report("경찰 발견: 은행 앞", 0.6f)
        /// </summary>
        /// <param name="kind">11/27: 미리 준비한 말의 종류 (cop·chased·loot·cuffed·jailed·freed·ally·arrive·suggest·chase·notice). 있으면 생각 없이 바로 말한다</param>
        /// <param name="place">미리 준비한 말의 {장소} 자리</param> <param name="name">{이름} 자리</param>
        public void Report(string evt, float chance = 1f, bool urgent = false, string kind = null, string place = null, string name = null)
        {
            if (!Active || busy || string.IsNullOrWhiteSpace(evt)) return;
            if (UnityEngine.Random.value > chance || !ProactiveReady(urgent)) return;
            StartCoroutine(Proactive(evt, kind, place, name));
        }

        /// <summary>사람이 누구랑 대화 중인가 (마지막 대답 뒤 20초 안) — 그동안은 급한 일 아니면 끼어들지 않는다</summary>
        static bool ConversationActive()
        {
            float t = Time.realtimeSinceStartup;
            foreach (var p in partners.Values) if (p.until > t) return true;
            return false;
        }

        /// <summary>시킨 일 도착 보고: 먼저 말하기 간격 제한(20·45초)은 안 받는다 — 시킨 일에 대한 대답이니까. 송신 중·무전 쿨다운·방금 누가 말함만 본다</summary>
        bool ReportReady()
        {
            if (busy || !Connected || (injector != null && injector.IsInjecting)) return false;
            if (radioLog.Count > 0 && Time.realtimeSinceStartup - radioLog[radioLog.Count - 1].at < 3f) return false;
            if (NearTeamHuman() != null) return true;
            var p = Policy; string why;
            return p == null || p.CanTransmit(Slot, Now, out why);
        }

        bool ProactiveReady(bool urgent = false)
        {
            float t = Time.realtimeSinceStartup;
            if (!urgent && ConversationActive()) return false;
            float k = urgent ? 0.35f : 1f;   // 11/25 v2: 동료가 잡힘·쫓김·망보다 경찰 발견 같은 급한 일은 간격을 짧게
            if (t - lastProactiveAt < proactiveGapSec * k || t - myProactiveAt < proactivePerBotGapSec * k) return false;
            if (t - lastHumanSpeechAt < quietAfterHumanSec) return false;
            if (radioLog.Count > 0 && t - radioLog[radioLog.Count - 1].at < 4f) return false;   // 방금 누가 말했으면 잠깐 쉰다
            if (!Connected || (injector != null && injector.IsInjecting)) return false;
            if (NearTeamHuman() != null) return true;   // 가까이 말하면 되니 무전 쿨다운은 상관없다
            var p = Policy; string why;
            return p == null || p.CanTransmit(Slot, Now, out why);
        }

        bool proactiveThinking, cancelProactive;

        IEnumerator Proactive(string evt, string kind = null, string place = null, string name = null)
        {
            lastProactiveAt = myProactiveAt = Time.realtimeSinceStartup;
            busy = true; proactiveThinking = true; cancelProactive = false;
            try
            {
                l1 = "먼저 말하기: " + evt; l2 = l3 = "";
                if (ServerDown) { l3 = SpeechServerLauncher.Waiting ? "AI 준비 중 → 이번엔 조용히" : "서버 없음 → 조용히"; yield break; }
                var sw = Stopwatch.StartNew();
                SpeechResult said = null; string err = null;
                // 11/27 미리 준비한 말이 있으면 생각(LLM 1~1.5초) 없이 바로. 목소리까지 미리 만들어 둔 말이면 TTS 도 0초
                float[] prePcmReady; int preRateReady;
                string ready = TakePreLine(kind, place, name, out prePcmReady, out preRateReady);
                if (ready != null)
                {
                    proactiveThinking = false;
                    said = new SpeechResult { action = "radio", say = ready, tone = "평범", quickChatId = -1, reason = "미리 준비한 말", model = "pre", mode = "tobe", newFacts = new MemoryFact[0], order = "none" };
                    if (prePcmReady != null) { preSay = ready; prePcm = prePcmReady; preRate = preRateReady; preDone = true; }
                    l2 = $"[{llm.PersonaName}] 먼저(미리 준비) → \"{ready}\"  ({kind}{(prePcmReady != null ? ", 목소리도 미리" : "")})";
                    Debug.Log("[BotVoice] " + l2 + "  | 일: " + evt);
                    var nh = NearTeamHuman();
                    yield return Speak(said, sw, 0, false, nh != null);
                    if (nh != null && lastSpoke) Glance(nh.slot, lastSpeechSec + 1f);
                    if (lastSpoke && (kind == "cuffed" || kind == "jailed")) OfferRescue();
                    yield break;
                }
                string situation = Situation(null) + " 방금 일: " + evt + ".";
                yield return llm.Generate(situation, "", history.ToArray(), r => said = r, e => err = e);
                proactiveThinking = false;
                if (cancelProactive) { l3 = "사람이 불러서 먼저 말하기 접음"; yield break; }
                if (err != null)
                {
                    l2 = "LLM 실패: " + Short(err);
                    MarkServerDown("LLM", err);
                    yield break;
                }
                ServerUp();
                l2 = $"[{llm.PersonaName}] 먼저 → {said.action} \"{said.say}\"  ({said.reason})  LLM {sw.ElapsedMilliseconds}ms";
                Debug.Log("[BotVoice] " + l2 + "  | 상황: " + situation);
                // LLM 이 응답을 못 해서 서버가 비상 대사("어? 잘 안 들렸어")를 줬다 → 아무도 말 안 걸었는데 그 말은 어색하니 퀵챗으로
                if (said.model == "canned" || (said.reason ?? "").Contains("비상")) { l3 = "LLM 응답 없음 → 조용히"; yield break; }
                var nearHuman = NearTeamHuman();
                yield return Speak(said, sw, 0, false, nearHuman != null);
                if (nearHuman != null && lastSpoke) Glance(nearHuman.slot, lastSpeechSec + 1f);   // 옆 사람한테 한 말이면 그 사람을 보면서
                if (lastSpoke && (kind == "cuffed" || kind == "jailed")) OfferRescue();
            }
            finally { busy = false; proactiveThinking = false; cancelProactive = false; }
        }

        // ── 게임 알림 → 먼저 말하기 ──
        static void EnsureSubscribed()
        {
            var m = MatchManager.Instance;
            INotificationBus bus = m != null ? m.Notify : null;
            if (!ReferenceEquals(bus, subscribedBus))
            {
                if (subscribedBus != null) subscribedBus.Noticed -= OnNotice;
                subscribedBus = bus;
                if (bus != null) bus.Noticed += OnNotice;
            }
            if (!ffSubscribed) { CatchTheThief.Game.Items.FriendlyFire.Attempted += OnFriendlyFire; ffSubscribed = true; }   // 11/28 같은 편이 나한테 무기를 씀
            IVoiceSystem voice = m != null ? m.Voice : null;   // LocalRawUtterance(pcm, 가까이 말인가)
            if (!ReferenceEquals(voice, subscribedVoice))
            {
                if (subscribedVoice != null) subscribedVoice.LocalRawUtterance -= OnLocalRaw;
                subscribedVoice = voice;
                if (voice != null) voice.LocalRawUtterance += OnLocalRaw;
                rawEar = voice != null;
            }
        }

        /// <summary>이 PC 사람이 말했다(무전 또는 가까이) — 가면 씌우기 전 원래 목소리로 받아쓴다</summary>
        static void OnLocalRaw(float[] pcm, bool near)
        {
            var m = MatchManager.Instance;
            if (m == null || m.State == null || m.Voice == null) return;
            int slot = m.Voice.LocalSpeaker;
            PlayerState speaker = m.State.Find(slot);   // F2 로 봇 몸을 잡고 있으면 isBot 이어도 지금은 사람이 말한 것
            if (speaker == null) return;
            BotVoice ear = null;
            foreach (var b in All) if (b.Active) { ear = b; break; }
            if (ear == null) return;
            if (near && !AnyBotHears(slot)) { lastMine = "[가까이] (받아쓰기 안 함)"; Skip("가까이 말했는데 들리는 거리(약 16m)에 봇이 없음 — 멀면 V 무전으로"); return; }   // 받아쓰기도 안 한다
            if (near && !EarAccept(slot, ref pcm)) { lastMine = "[가까이] (받아쓰기 안 함)"; return; }
            lastHumanSpeechAt = Time.realtimeSinceStartup;
            ear.StartCoroutine(ear.Listen(slot, speaker, pcm, true, near));
        }

        static void OnNotice(Notice n)
        {
            if (n.targetSlot >= 0 || string.IsNullOrEmpty(n.text) || n.text == "매치 시작") return;   // 개인 알림·시작 알림은 넘어감
            float chance = n.tone == NoticeTone.Alarm ? 0.5f : 0.25f;
            string evt = "알림 '" + n.text + (string.IsNullOrEmpty(n.subtitle) ? "" : " — " + n.subtitle) + "'";
            var cands = new List<BotVoice>();
            bool urgent = n.tone == NoticeTone.Alarm;
            foreach (var b in All) if (b.Active && !b.busy && b.Hears(n.audience) && b.ProactiveReady(urgent)) cands.Add(b);
            if (cands.Count == 0) return;
            string kind = n.text.Contains("신고") || n.text.Contains("폭행") ? "notice" : null;
            cands[UnityEngine.Random.Range(0, cands.Count)].Report(evt, chance, urgent, kind);
        }

        bool Hears(Audience a)
        {
            var s = body.State;
            switch (a)
            {
                case Audience.Police: return s.UsesPoliceKit;
                case Audience.Thief: return s.ActsAsThief;
                default: return true;
            }
        }

        // ── 자기 관찰 → 먼저 말하기 (행동 AI 코드는 읽기만. 동규가 Report 를 직접 부르면 이 부분은 줄이면 된다) ──
        void Observe()
        {
            var s = body.State;
            var ctx = bot != null ? bot.Context : null;
            TrackHunt(ctx);
            WarnCars();
            LootBanter(ctx);
            PurchaseReport(ctx);
            TunnelReport(ctx);
            MaybePrepare();
            MaybeSuggest(ctx);
            int cops = CountCops(ctx);
            int loot = s.carried.Count;
            int target = ctx != null ? ctx.TargetSlot : -1;
            string act = ctx != null ? TopActivity(ctx.Activity) : "";   // (지금은 기록만)
            // 시킨 곳에 도착하면 보고한다 (행동 AI → 발화 AI). 지금 말할 수 없으면 12초 동안 다시 시도
            var od = ctx != null ? ctx.Order : null;
            if (od != null && od.kind == OrderKind.Rescue && od.Arrived && !od.reported && ReportReady())
            {
                od.reported = true;
                StartCoroutine(Proactive($"부탁받은 대로 잡혀 있던 {NameOfSlot(od.rescueSlot)} 풀려남 (구출 끝)"));
            }
            if (od != null && (od.Arrived || od.failed) && !od.reported && (od.kind == OrderKind.GoZone || od.kind == OrderKind.ComeHere))
            {
                if (od.failed && od.progressAt <= 0f) od.progressAt = ctx.Now;
                float since = od.failed ? ctx.Now - od.progressAt : ctx.Now - od.arrivedAt;
                if (ReportReady())
                {
                    od.reported = true;
                    string where = od.kind == OrderKind.GoZone ? od.zoneName : "부른 동료";
                    StartCoroutine(Proactive(od.failed ? $"동료가 {where} 쪽으로 오라고 했는데 길이 막혀서 못 감"
                                           : od.kind == OrderKind.GoZone ? $"동료가 불러서 {od.zoneName}에 도착함" : "부른 동료 옆에 도착함",
                                           od.failed ? null : "arrive", od.kind == OrderKind.GoZone ? od.zoneName : null));
                }
                else if (since > 40f) od.reported = true;
            }
            if (lastCops >= 0 && !ObserveMore(ctx, s, cops, act))   // 첫 관찰은 기준만 잡는다. 급한 보고(11/25 v2)를 했으면 아래는 건너뛴다
            {
                if (s.ActsAsThief && cops > 0 && lastCops == 0) { string cp = CopPlace(ctx); Report("경찰 봄 — " + cp, 0.45f, false, "cop", cp); }
                else if (loot > lastLoot) Report("장물 하나 챙김", 0.25f, false, "loot");
                else if (s.condition != lastCond)
                {
                    if (s.condition == PlayerCondition.Cuffed) Report("경찰한테 수갑 채워짐", 0.6f, true, "cuffed");
                    else if (s.condition == PlayerCondition.Jailed) Report("유치장에 갇힘", 0.5f, true, "jailed");
                    else if (s.condition == PlayerCondition.Downed) Report("맞고 쓰러짐", 0.4f);
                    else if (lastCond == PlayerCondition.Jailed && s.condition == PlayerCondition.Normal) Report("유치장에서 풀려남", 0.5f, false, "freed");
                }
                else if (s.UsesPoliceKit && target >= 0 && target != lastTarget) { string tp = PlaceOfSlot(target); Report("도둑 하나 쫓기 시작함 (" + tp + ")", 0.3f, false, "chase", tp); }
                // 행동 이름이 바뀔 때마다 말하는 건 뺐다 (보고서처럼 들리고, 잠입 경찰 행동 이름이 새어 나갈 수 있음)
                else if (act != lastActivity && PlanTalk.ContainsKey(act) && Time.realtimeSinceStartup - lastPlanTalkAt > 45f)
                {
                    // 큰 계획은 한마디 하고 간다 (팀워크 — 같은 일에 둘이 몰리지 않게). 45초에 한 번
                    lastPlanTalkAt = Time.realtimeSinceStartup;
                    Report(PlanTalk[act], 0.45f);
                }
            }
            lastCops = cops; lastLoot = loot; lastCond = s.condition; lastTarget = target; lastActivity = act;
        }

        // ═════════════ 먼저 할 말 미리 준비 (11/27, "AI 가 먼저 할 말을 미리 예상") ═════════════
        // 먼저 말하기는 일이 생긴 뒤 Gemini(1~1.5초) + 목소리(0.4초)를 기다려서 1.4~1.7초 늦었다.
        // 이제는 지금 상황으로 "곧 생길 만한 일마다 그 순간 할 한마디"를 한 번에 받아 두고(봇마다 1~2분에 한 번, 상황이 바뀌면 더 빨리),
        // 자리 표시({장소}·{이름})가 없는 말은 목소리까지 미리 만들어 둔다 → 일이 생기면 0초(목소리 미리) 또는 약 0.3초(장소 넣어 합성).
        // 같은 편에 사람이 없으면 들을 사람이 없으니 준비하지 않는다 (무료 한도 아끼기). 준비가 없으면 예전처럼 그 자리에서 생각한다.
        public static bool UsePreLines = true;
        [Tooltip("미리 준비한 말을 새로 받는 간격(초). 잡힘·장물·위치가 바뀌면 20초 뒤부터 다시 받는다")] public float preRefreshSec = 120f;
        class PreLine { public string text; public float[] pcm; public int rate; public float at; }
        readonly Dictionary<string, PreLine> preLines = new Dictionary<string, PreLine>();
        string preKey = "";
        float preAt = -999f, preNextTry;
        bool preLoading;
        static float preAnyAt = -999f;
        /// <summary>팀원 패널·시험용: 지금 준비돼 있는 말 ("cop=… / loot=…")</summary>
        public string PreLinesText { get { var parts = new List<string>(); foreach (var kv in preLines) parts.Add(kv.Key + (kv.Value.pcm != null ? "♪" : "") + "=" + kv.Value.text); return string.Join(" / ", parts); } }

        static KeyValuePair<string, string> KV(string k, string v) { return new KeyValuePair<string, string>(k, v); }
        static readonly KeyValuePair<string, string>[] ThiefKinds =
        {
            KV("cop", "경찰을 봄 — 본 곳 {장소}"),
            KV("chased", "경찰이 나를 쫓아오기 시작함 (도망치는 중)"),
            KV("loot", "장물을 하나 챙김 (이제 아지트로 가져가야 함)"),
            KV("cuffed", "경찰한테 수갑이 채워짐 — 동료한테 구해 달라고"),
            KV("jailed", "유치장에 갇힘 — 동료한테 꺼내 달라고"),
            KV("freed", "유치장에서 풀려남"),
            KV("ally", "같은 편 {이름} 이(가) 경찰한테 수갑 차는 걸 봄 — 본 곳 {장소}"),
            KV("arrive", "동료가 오라던 {장소}에 도착함"),
            KV("suggest", "같은 편 동료한테 {장소} 같이 털러 가자고 먼저 제안함"),
        };
        static readonly KeyValuePair<string, string>[] PoliceKinds =
        {
            KV("chase", "도둑을 발견해서 쫓기 시작함 — 도둑이 있는 곳 {장소}"),
            KV("notice", "시민 신고 알림이 뜸"),
            KV("arrive", "동료가 오라던 {장소}에 도착함"),
            KV("suggest", "같은 편 동료한테 {장소} 쪽 같이 지키자고 먼저 제안함"),
        };

        static bool AnyBusy() { foreach (var b in All) if (b.busy) return true; return false; }

        /// <summary>같은 편에 사람이 있나 (봇 말을 들을 사람). 호스트만 안다 — 판단에만 쓰고 말로 새지 않는다</summary>
        bool HumanOnMySide()
        {
            var m = MatchManager.Instance;
            if (m == null || m.State == null) return false;
            foreach (var p in m.State.players) if (p != null && p.slot != Slot && !p.isBot && SameSide(p)) return true;
            return false;
        }

        void MaybePrepare()
        {
            if (!UsePreLines || preLoading || busy || !SpeechBackend.InGame || ServerDown || llm == null) return;
            float t = Time.realtimeSinceStartup;
            if (t < preNextTry || t - preAnyAt < 3f || !HumanOnMySide()) return;
            var s = body.State;
            string key = (s.ActsAsThief ? "T" : "P") + (int)s.condition + (s.HasLoot ? "L" : "");   // 위치는 넣지 않는다 ({장소} 자리로 채운다) — 걸을 때마다 다시 받으면 한도가 금방 찬다
            bool usedOften = s.ActsAsThief ? !preLines.ContainsKey("cop") || !preLines.ContainsKey("chased") || !preLines.ContainsKey("loot") : !preLines.ContainsKey("chase");   // 자주 생기는 일의 말을 써 버렸다
            bool stale = preLines.Count == 0 || t - preAt > preRefreshSec || ((key != preKey || usedOften) && t - preAt > 30f);
            if (!stale) return;
            preAnyAt = t; preNextTry = t + 15f;   // 실패하면 15초 뒤 다시
            StartCoroutine(PrepareLines(key));
        }

        IEnumerator PrepareLines(string key)
        {
            preLoading = true;
            try
            {
                var kinds = body.State.ActsAsThief ? ThiefKinds : PoliceKinds;
                Dictionary<string, string> got = null; string err = null;
                yield return llm.Prepare(Situation(null), history.ToArray(), kinds, r => got = r, e => err = e);
                if (got == null) { if (err != null) Debug.Log($"[BotVoice] [{Persona}] 미리 준비 실패: {Short(err)}"); yield break; }
                float t = Time.realtimeSinceStartup;
                preLines.Clear();
                foreach (var kv in got)
                {
                    // 장소·이름이 들어갈 말인데 LLM 이 실제 이름을 써 버렸으면("박물관에 경찰 떴다") 자리 표시로 바꾼다 — 안 그러면 은행에서 본 경찰을 박물관이라고 말한다
                    string text = kv.Value, desc = "";
                    foreach (var k in kinds) if (k.Key == kv.Key) desc = k.Value;
                    var mm = MatchManager.Instance;
                    if (desc.Contains("{장소}") && !text.Contains("{장소}") && mm != null && mm.zones != null)
                        foreach (var z in mm.zones) if (z != null && !string.IsNullOrEmpty(z.displayName) && text.Contains(z.displayName)) { text = ReplaceFirst(text, z.displayName, "{장소}"); break; }
                    if (desc.Contains("{이름}") && !text.Contains("{이름}"))
                        foreach (var n in KnownNames()) if (n.Length > 0 && text.Contains(n)) { text = ReplaceFirst(text, n, "{이름}"); break; }
                    preLines[kv.Key] = new PreLine { text = text, at = t };
                }
                preKey = key; preAt = t; preNextTry = t + 30f;
                // 목소리도 미리 — 자리 표시가 없는 말만. TTS 는 한 번에 하나라서 다른 봇이 대답을 만드는 중이면 기다린다
                foreach (var kv in new List<KeyValuePair<string, PreLine>>(preLines))
                {
                    if (kv.Value.text.IndexOf('{') >= 0) continue;
                    float w0 = Time.realtimeSinceStartup;
                    while (AnyBusy() && Time.realtimeSinceStartup - w0 < 10f) yield return null;
                    var pl = kv.Value;
                    yield return tts.Synthesize(pl.text, (p, sr, ms) => { pl.pcm = p; pl.rate = sr; }, e => { }, true);
                }
            }
            finally { preLoading = false; }
        }

        static readonly Regex SlotWithParticle = new Regex(@"\{(장소|이름)\}\s*(에서|에|쪽에|쪽|으로|로|이가|이|가|은|는|도)?\s*");

        /// <summary>이 일에 미리 준비한 말 (없으면 null). 쓴 말은 지운다 (같은 말 반복 금지) — 곧 새로 받는다</summary>
        string TakePreLine(string kind, string place, string name, out float[] pcm, out int rate)
        {
            pcm = null; rate = 0;
            PreLine pl;
            if (!UsePreLines || kind == null || !preLines.TryGetValue(kind, out pl) || Time.realtimeSinceStartup - pl.at > 180f) return null;
            preLines.Remove(kind);
            preNextTry = Mathf.Min(preNextTry, Time.realtimeSinceStartup + 10f);
            string s = pl.text;
            string sp = ShortPlace(place);
            if (s.Contains("{장소}")) s = sp.Length > 0 ? FillSlot(s, "{장소}", sp) : SlotWithParticle.Replace(s, m => m.Groups[1].Value == "장소" ? "" : m.Value);
            if (s.Contains("{이름}")) s = !string.IsNullOrEmpty(name) ? FillSlot(s, "{이름}", name) : SlotWithParticle.Replace(s, "");
            s = s.Replace("{", "").Replace("}", "").Trim();
            if (s.Length < 2) return null;
            if (s == pl.text && pl.pcm != null) { pcm = pl.pcm; rate = pl.rate; }
            return s;
        }

        static string ReplaceFirst(string s, string what, string with) { int i = s.IndexOf(what, StringComparison.Ordinal); return i < 0 ? s : s.Substring(0, i) + with + s.Substring(i + what.Length); }

        /// <summary>같은 판에서 불릴 수 있는 이름 (봇 페르소나·사람 닉네임·"N번")</summary>
        static List<string> KnownNames()
        {
            var names = new List<string>();
            foreach (var b in All) if (!string.IsNullOrEmpty(b.Persona)) names.Add(b.Persona);
            var m = MatchManager.Instance;
            if (m != null && m.State != null) foreach (var p in m.State.players) if (p != null) { if (!string.IsNullOrEmpty(p.displayName)) names.Add(p.displayName); names.Add((p.slot + 1) + "번"); }
            return names;
        }

        /// <summary>자리 표시를 채우고 바로 뒤 조사를 받침에 맞춘다 ("{이름}이" + 수아 → "수아가", "{장소}으로" + 은행 → "은행으로")</summary>
        static string FillSlot(string s, string slot, string value)
        {
            int i = s.IndexOf(slot, StringComparison.Ordinal);
            if (i < 0) return s;
            string after = s.Substring(i + slot.Length);
            bool bat = Batchim(value);
            string[][] pairs = { new[] { "이가", "이", "가" }, new[] { "이", "이", "가" }, new[] { "가", "이", "가" }, new[] { "은", "은", "는" }, new[] { "는", "은", "는" },
                                 new[] { "을", "을", "를" }, new[] { "를", "을", "를" }, new[] { "으로", "으로", "로" }, new[] { "로", "으로", "로" } };
            foreach (var p in pairs)
                if (after.StartsWith(p[0]) && (after.Length == p[0].Length || !char.IsLetter(after[p[0].Length]) || p[0].Length == 2))
                {
                    string fixedP = p[0] == "으로" || p[0] == "로" ? (bat && !value.EndsWith("ㄹ") ? "으로" : "로") : (bat ? p[1] : p[2]);
                    after = fixedP + after.Substring(p[0].Length);
                    break;
                }
            return s.Substring(0, i) + value + after;
        }

        /// <summary>"은행 안"→"은행", "은행 근처"→"은행 근처", "은행에서 80m쯤 떨어진 길"→"은행 쪽"</summary>
        static string ShortPlace(string place)
        {
            if (string.IsNullOrEmpty(place)) return "";
            int i = place.IndexOf("에서 ", StringComparison.Ordinal);
            if (i > 0 && place.Contains("m쯤")) return place.Substring(0, i) + " 쪽";
            if (place.EndsWith(" 안")) return place.Substring(0, place.Length - 2);
            return place;
        }

        // ═════════════ AI 가 먼저: 사람한테 "차 와!" · 같이 하자고 제안 · 잡히면 서로 구하러 감 (11/27) ═════════════
        readonly Dictionary<int, float> carWarnedAt = new Dictionary<int, float>();
        static float lastCarWarnAny = -999f;
        static readonly string[] CarWarn = { "야 차!", "차 와 비켜", "뒤에 차!", "차 조심", "차 온다", "비켜 차!" };

        /// <summary>같은 편 사람이 차도 위에 있는데 빠른 차가 그쪽으로 오면 LLM 없이 바로 외친다 (가까우면 육성, 아니면 무전)</summary>
        bool WarnCars()
        {
            if (busy || body == null || body.State.condition != PlayerCondition.Normal) return false;
            var m = MatchManager.Instance;
            if (m == null || m.State == null) return false;
            float t = Time.realtimeSinceStartup;
            if (t - lastCarWarnAny < 4f) return false;
            foreach (var p in m.State.players)
            {
                if (p == null || p.slot == Slot || p.isBot || !SameSide(p) || p.condition != PlayerCondition.Normal) continue;   // 사람 동료만
                var pc = m.Controller(p.slot);
                if (pc == null) continue;
                Vector3 hp = pc.transform.position;
                if (!CatchTheThief.Game.World.TrafficSystem.OnCarriageway(hp)) continue;
                float eta;
                if (!CatchTheThief.Game.World.TrafficSystem.CarComing(hp, 24f, out eta) || eta > 3f || eta < 0.5f) continue;
                float d = DistTo(hp);
                bool near = d <= 18f;
                if (!near && (d > 40f || !OnRadioWith(p))) continue;   // 차가 보이는 거리에서만
                float last;
                if (carWarnedAt.TryGetValue(p.slot, out last) && t - last < 15f) continue;
                carWarnedAt[p.slot] = lastCarWarnAny = t;
                string line = Pick(CarWarn);
                Debug.Log($"[BotVoice] [{Persona}] 차 경고 → {NameOfSlot(p.slot)}: \"{line}\" (차 {eta:0.0}초 뒤, {(near ? "육성" : "무전")})");
                Say(line, near);
                return true;
            }
            return false;
        }

        static float lastSuggestAt = -999f;
        [Tooltip("봇이 사람 동료한테 같이 할 일을 먼저 제안하는 간격(초, 봇 전체)")] public float suggestGapSec = 150f;

        /// <summary>가끔 사람 동료한테 같이 할 일을 먼저 제안한다 ("은행 같이 털자") — 말한 대로 자기도 그쪽 장물을 노린다</summary>
        void MaybeSuggest(BotContext ctx)
        {
            float t = Time.realtimeSinceStartup;
            if (ctx == null || busy || t - lastSuggestAt < suggestGapSec || !BotBrain.Normal(ctx) || body.State.HasLoot) return;
            if (ctx.Order != null && ctx.Order.Active(ctx.Now)) return;
            if (!HumanOnMySide() || !ProactiveReady()) return;
            lastSuggestAt = t;
            if (UnityEngine.Random.value > 0.5f) { lastSuggestAt = t - suggestGapSec * 0.6f; return; }   // 늘 제안하지는 않는다
            var zone = ctx.View.Zone(ctx.PreferredZone);
            if (zone == null) { var all = Tactics.Strongholds(ctx); if (all.Count > 0) zone = all[UnityEngine.Random.Range(0, all.Count)]; }
            if (zone == null) return;
            bool thief = body.State.ActsAsThief;
            if (thief) { ctx.FocusZone = zone.zoneId; ctx.FocusUntil = ctx.Now + 120f; ctx.PreferredZone = zone.zoneId; }
            Report($"같은 편 동료한테 {zone.displayName} 같이 {(thief ? "털러 가자" : "지키자")}고 먼저 제안함 (나는 {zone.displayName}로 감)", 1f, false, "suggest", zone.displayName);
        }

        /// <summary>내가 잡혀서 구해 달라고 했다 → 무전을 들은 같은 편 봇 하나가 "기다려 간다" 하고 구하러 간다 (봇끼리도 말로 움직인다)</summary>
        void OfferRescue()
        {
            BotVoice best = null; float bestD = float.MaxValue;
            foreach (var b in All)
            {
                if (b == this || !b.Active || b.busy || b.body == null || !b.body.State.ActsAsThief || !b.SameSide(body.State) || CantMoveReason(b.body.State).Length > 0) continue;
                if (!b.OnRadioWith(body.State) && !b.HearsNearFrom(Slot)) continue;
                var c = b.bot != null ? b.bot.Context : null;
                if (c == null || (c.Order != null && c.Order.Active(c.Now))) continue;
                float d = Vector3.Distance(b.body.transform.position, body.transform.position) + (b.body.State.HasLoot ? 80f : 0f);
                if (d < bestD) { bestD = d; best = b; }
            }
            if (best == null || UnityEngine.Random.value > 0.75f) return;
            best.StartCoroutine(best.AnswerRescue(Slot));
        }

        IEnumerator AnswerRescue(int who)
        {
            yield return new WaitForSeconds(UnityEngine.Random.Range(0.7f, 1.5f));
            if (!Active || busy) yield break;
            GiveOrder(OrderKind.Rescue, null, who, who);
            LastOrder = $"(봇끼리) {NameOfSlot(who)} 구해 달라고 함 → {Persona} 구하러 감";
            LastOrderAt = Time.realtimeSinceStartup;
            Debug.Log($"[BotVoice] [{Persona}] {NameOfSlot(who)} 구해 달라는 무전 → 구하러 감");
            Say(Pick(AckRescue), !OnRadioWith(SlotState(who)));
        }

        /// <summary>(경찰) 잡으라고 한 도둑: 지시한 동료가 무전으로 계속 알려 준다고 보고 기억을 새로 고친다 → 추격 행동이 이어받는다</summary>
        void TrackHunt(BotContext ctx)
        {
            if (ctx == null || ctx.HuntSlot < 0) return;
            if (ctx.Now >= ctx.HuntUntil) { ctx.HuntSlot = -1; return; }
            var pc = SlotBody(ctx.HuntSlot);
            var st = SlotState(ctx.HuntSlot);
            if (pc == null || st == null || st.condition == PlayerCondition.Jailed) { ctx.HuntSlot = -1; return; }
            ctx.Memory.Record(ctx.View.Observe(pc), ctx.Now);
        }

        // ── 먼저 말 걸기·보고 강화 (11/25 v2) ──
        // 사람끼리 무전에서 실제로 하는 말: "나 쫓겨!", "민수 잡힌다!", "은행에 경찰 있어", "망 보는데 경찰 온다", "내가 유치장 열게"
        readonly Dictionary<int, PlayerCondition> allySeen = new Dictionary<int, PlayerCondition>();
        float lastPlanTalkAt = -999f;
        static readonly Dictionary<string, string> PlanTalk = new Dictionary<string, string>
        {
            { "동료 구출", "잡힌 동료 내가 구하러 감" }, { "유치장 열기", "내가 유치장 열러 감" },
            { "상급 장물", "금고 장물 노리러 감" }, { "카드키 삽입", "카드키 들고 금고 열러 감" },
        };

        /// <summary>급한 보고 (망보기 경찰 발견 · 쫓김 · 동료 수갑). 보고를 시도했으면 true</summary>
        bool ObserveMore(BotContext ctx, PlayerState s, int cops, string act)
        {
            if (ctx == null) return false;
            if (s.ActsAsThief && WarnHumans(ctx)) return true;
            var od = ctx.Order;
            // 망 보다가 경찰이 보이면 바로 (확률 100%, 급함)
            if (od != null && od.kind == OrderKind.Watch && od.Active(ctx.Now) && cops > 0 && lastCops == 0)
            { string cp = CopPlace(ctx); Report("망 보다가 경찰 발견 — " + cp + " 쪽에서 오는 중", 1f, true, "cop", cp); return true; }
            // 쫓기기 시작함
            if (s.ActsAsThief && act == "도주" && lastActivity != "도주") { Report("경찰한테 쫓기는 중 (" + WhereAmI() + ")", 0.5f, true, "chased", WhereAmI()); return true; }
            // 같은 편 동료가 잡히는 걸 봤다 (수갑·체포 홀드)
            if (s.ActsAsThief && ctx.Sense != null)
            {
                foreach (var o in ctx.Sense.Visible)
                {
                    if (!Tactics.IsAllyForThief(o) || o.slot == Slot) continue;
                    PlayerCondition before;
                    bool had = allySeen.TryGetValue(o.slot, out before);
                    allySeen[o.slot] = o.condition;
                    if (had && before != PlayerCondition.Cuffed && o.condition == PlayerCondition.Cuffed)
                    { Report($"동료 {NameOfSlot(o.slot)} 경찰한테 수갑 채워짐 ({PlaceOf(o.position)})", 0.8f, true, "ally", PlaceOf(o.position), NameOfSlot(o.slot)); return true; }
                }
            }
            return false;
        }

        // ── 사람 동료에게 "뒤에 경찰!" (11/25 v3) ──
        // 봇이 본 경찰이 같은 편 사람 쪽으로 다가가면(12m 안, 그쪽으로 걷는 중) 바로 외친다. LLM 을 거치지 않는다 (급한 말은 1초가 아깝다)
        // 가까우면(14m) 육성, 멀면 무전(같은 채널일 때). 같은 사람에게는 25초에 한 번, 봇 전체로는 6초에 한 번
        readonly Dictionary<int, float> warnedAt = new Dictionary<int, float>();
        static float lastWarnAny = -999f;

        bool WarnHumans(BotContext ctx)
        {
            if (ctx.Sense == null || busy || body == null) return false;
            var m = MatchManager.Instance;
            if (m == null || m.State == null) return false;
            float t = Time.realtimeSinceStartup;
            if (t - lastWarnAny < 6f) return false;
            foreach (var cop in ctx.Sense.Visible)
            {
                if (!Tactics.IsPoliceLooking(cop) || cop.condition != PlayerCondition.Normal) continue;
                foreach (var p in m.State.players)
                {
                    if (p == null || p.slot == Slot || !SameSide(p) || p.condition != PlayerCondition.Normal || For(p.slot) != null) continue;   // 봇 말고 사람만
                    var pc = m.Controller(p.slot);
                    if (pc == null) continue;
                    float d = Vector3.Distance(cop.position, pc.transform.position);
                    if (d > 12f || Vector3.Distance(body.transform.position, pc.transform.position) > 30f) continue;
                    var seen = ctx.Memory.Get(cop.slot);
                    Vector3 toHuman = pc.transform.position - cop.position; toHuman.y = 0f;
                    bool coming = d < 6f || (seen != null && seen.velocity.magnitude > 0.8f && Vector3.Dot(seen.velocity.normalized, toHuman.normalized) > 0.5f);
                    if (!coming) continue;
                    float last;
                    if (warnedAt.TryGetValue(p.slot, out last) && t - last < 25f) continue;
                    bool near = Within(p.slot, 14f);
                    if (!near && !OnRadioWith(p)) continue;
                    warnedAt[p.slot] = lastWarnAny = t;
                    string n = NameOfSlot(p.slot);
                    string[] lines = { Vocative(n) + " 경찰 온다", n + " 뒤에 경찰", "야 경찰 붙었어 튀어", Vocative(n) + " 튀어 경찰" };
                    string line = lines[UnityEngine.Random.Range(0, lines.Length)];
                    Debug.Log($"[BotVoice] [{Persona}] 경고 → {n}: \"{line}\" (경찰과 {d:0}m, {(near ? "육성" : "무전")})");
                    Say(line, near);
                    return true;
                }
            }
            return false;
        }

        /// <summary>보이는(없으면 기억하는) 가장 가까운 경찰의 장소</summary>
        string CopPlace(BotContext ctx)
        {
            var c = Tactics.NearestVisible(ctx, Tactics.IsPoliceLooking, 60f);
            if (c.HasValue) return PlaceOf(c.Value.position);
            var r = Tactics.NearestRemembered(ctx, Tactics.IsPoliceLooking, 30f);
            return r != null ? PlaceOf(r.info.position) : "근처";
        }

        static string PlaceOfSlot(int slot)
        {
            var m = MatchManager.Instance;
            var pc = m != null ? m.Controller(slot) : null;
            return pc != null ? PlaceOf(pc.transform.position) : "";
        }

        // 행동 AI 의 행동 이름 → 사람이 하는 말. 모르는 이름은 넘기지 않는다 (이상한 말·정체 노출 방지)
        static readonly Dictionary<string, string> DoingText = new Dictionary<string, string>
        {
            { "하급 장물", "장물 털러 가는 중" }, { "중급 장물", "장물 털러 가는 중" }, { "상급 장물", "금고 장물 노리는 중" },
            { "장물 제출", "아지트에 장물 넣으러 가는 중" }, { "떨어진 장물 줍기", "떨어진 장물 주우러 가는 중" },
            { "도주", "경찰 피해서 도망치는 중" }, { "동료 구출", "잡힌 동료 구하러 가는 중" }, { "유치장 열기", "유치장 열러 가는 중" },
            { "숟가락 탈옥", "유치장에서 탈출하는 중" }, { "수감 대기", "유치장에 갇혀 있음" }, { "상점", "아지트 상점 들르는 중" },
            { "배회", "그냥 돌아다니는 중" }, { "색출 지목", "색출 투표 고민 중" }, { "카드키 삽입", "금고에 카드키 꽂으러 가는 중" },
            { "동료 지키기", "동료 옆에 붙어 있음" }, { "지시: 수갑 풀기", "잡힌 동료 수갑 푸는 중" }, { "지시: 유치장 열기", "유치장 열러 가는 중" },
            { "순찰", "순찰 중" }, { "기억 위치 수색", "도둑 봤던 데 뒤지는 중" }, { "달아난 쪽 추적", "도망간 도둑 쫓는 중" },
            { "체포 홀드", "도둑 잡는 중" }, { "수갑 먼저", "도둑한테 수갑 채우는 중" }, { "경관봉", "도둑이랑 붙는 중" }, { "테이저건", "도둑이랑 붙는 중" },
            { "장물 회수", "장물 회수하러 가는 중" }, { "시민 돕기", "시민 도우러 가는 중" }, { "순간이동 대기", "순간이동 기다리는 중" },
            { "집중 경비 지정", "집중 경비 구역 정하는 중" }, { "게이지 방해", "도둑 방해하는 중" },
            // 잠입 경찰만 하는 일은 겉으로 보이는 일로 바꿔 말한다 (정체가 새지 않게)
            { "경찰과 접선", "그냥 돌아다니는 중" }, { "정보 발신", "그냥 돌아다니는 중" }, { "가짜 제출", "아지트에 장물 넣으러 가는 중" },
            { "표시 확인", "장물 보는 중" }, { "접선 받기", "순찰 중" },
            { "자리 기다리기", "동료가 털고 있는 장물 자리 옆에서 기다리는 중" }, { "차 피하기", "차 피해서 비키는 중" },
        };

        /// <summary>행동 AI 상태 → 사람 말 ("장물 털러 가는 중"). 팀원 패널도 쓴다</summary>
        public static string DoingOf(BotContext ctx) { return Doing(ctx); }

        static string Doing(BotContext ctx)
        {
            string top = ctx != null ? TopActivity(ctx.Activity) : "";
            var o = ctx != null ? ctx.Order : null;
            // 말로 시킨 일 하는 중 (방금 받았으면 행동 AI 가 다음 판단(0.3초)에서 바꾸기 전이라도 그 일로 말한다)
            if (o != null && o.Active(ctx.Now) && BotBrain.Normal(ctx) && (top == "동료 지시" || ctx.Now - o.issuedAt < 1.5f)) return o.Doing();
            if (top == OrderActions.TalkName) return ctx.BeforeTalk ?? "";   // 말 걸려서 멈춘 중 → 그 전에 하던 일
            string d;
            return top.Length > 0 && DoingText.TryGetValue(top, out d) ? d : "";
        }

        static int CountCops(BotContext ctx)
        {
            int cops = 0;
            if (ctx != null && ctx.Sense != null) foreach (var o in ctx.Sense.Visible) if (Tactics.IsPoliceLooking(o)) cops++;
            return cops;
        }

        static string TopActivity(string a)
        {
            if (string.IsNullOrEmpty(a) || a.Contains("없음") || a.Contains("사람 조작")) return "";
            int i = a.IndexOf(" · ", StringComparison.Ordinal);
            return i >= 0 ? a.Substring(0, i) : a;
        }

        // ═════════════════════════ 귀 ═════════════════════════

        /// <summary>마이크 없이 귀 테스트: 16kHz PCM 을 "슬롯 speakerSlot 이 말한 것"으로 넣는다 (ASR → 생각 → 말하기)</summary>
        public void HearTest(int speakerSlot, float[] pcm16k, bool near = false) { OnHeard(speakerSlot, pcm16k, near); }

        /// <summary>마이크 없이 "이 PC 사람이 원래 목소리로 말한 것" 넣기 (16kHz). 대화 시험·자동 시험용. near = V 없이 가까이 말한 것</summary>
        public static void HearRawTest(float[] pcm16k, bool near = false) { OnLocalRaw(pcm16k, near); }

        void OnHeard(int relaySlot, float[] pcm, bool near)
        {
            if (!Active || pcm == null) return;
            var m = MatchManager.Instance;
            PlayerState speaker = m != null && m.State != null ? m.State.Find(relaySlot) : null;
            if (speaker == null || speaker.isBot) return;   // 봇이 한 말은 받아쓰지 않는다 (이미 radioLog 에 글자로 들어가 있다)
            if (near && !AnyBotHears(relaySlot)) return;     // 가까이 말인데 들리는 거리에 봇이 없다

            // 같은 발화는 봇마다 한 번씩 들어온다 → 길이가 거의 같은 게 3초 안에 이미 있으면 다른 봇이 받아쓰는 중
            float t = Time.realtimeSinceStartup;
            // 11/30: 3초 → 0.6초. 이제 가까이 말을 말이 끝날 때마다 끊어 넘겨서, 같은 사람의 비슷한 길이 두 마디가 3초 안에 올 수 있다 (그걸 같은 발화로 보고 버리면 안 된다).
            //   봇마다 받는 같은 발화는 거의 같은 프레임에 온다
            recentUtter.RemoveAll(u => t - u.at > 0.6f);
            foreach (var u in recentUtter) if (u.speaker == relaySlot && Mathf.Abs(u.len - pcm.Length) <= 3200) return;
            recentUtter.Add(new Utter { speaker = relaySlot, len = pcm.Length, at = t });
            if (rawEar && m.Voice != null && (relaySlot == m.Voice.LocalSpeaker || relaySlot == m.Voice.RelaySlot))
            {
                if (CompareMaskedAsr) StartCoroutine(TranscribeMasked(pcm));   // 대답은 원래 목소리 쪽에서 이미 함
                return;
            }
            if (near && !EarAccept(relaySlot, ref pcm)) return;
            lastHumanSpeechAt = t;
            StartCoroutine(Listen(relaySlot, speaker, pcm, false, near));
        }

        // ── 11/30: 가까이 말 덩어리 다듬기 (받아쓰기 전에) ──
        // 빌드 시험 로그: 받아쓰기 113번 중 61번이 빈 결과였다 — 같은 방 사람들 말·스피커 소리가 마이크에 작게 들어온 덩어리.
        //   받아쓰기는 한 번에 하나씩이라(0.7~1초) 이런 덩어리가 앞에 있으면 진짜 말이 그만큼 밀린다.
        //   · 그 사람의 평소 말소리보다 훨씬 작은 덩어리는 받아쓰지 않는다 (내 입은 마이크 바로 앞이라 주변 소리보다 4~5배 크다)
        //     에디터 시험(주변 말 0.22배): 이걸 안 거르면 봇이 주변 말에 대답하느라 바빠서 정작 내 말에 한 대답이 '송신 거부: Busy'로 사라졌다
        //   · 덩어리 앞에 길게 붙은 작은 소리는 잘라 낸다 (송신이 주변 소리에 먼저 열리고 내 말은 그 뒤에 나온 경우)
        static readonly float[] earUsual = new float[32];
        static readonly float[] earUsualAt = new float[32];
        /// <summary>평소 말소리의 이 비율보다 작은 덩어리는 주변 소리로 본다 (0 = 끔)</summary>
        public static float EarQuietRatio = 0.3f;
        static bool EarAccept(int slot, ref float[] pcm)
        {
            if (pcm == null) return false;
            float top = CTT.Voice.EarCutter.TopLevel(pcm, 16000);
            if (slot >= 0 && slot < earUsual.Length)
            {
                float t = Time.realtimeSinceStartup;
                float usual = earUsual[slot] * Mathf.Pow(0.5f, (t - earUsualAt[slot]) / 120f);   // 한동안 말을 안 하면 기준이 천천히 내려간다 (마이크·자리 바뀜)
                if (EarQuietRatio > 0f && top < usual * EarQuietRatio)
                {
                    Skip($"가까이 소리가 평소 말소리보다 훨씬 작음 ({top:0.000} / 평소 {usual:0.000}) — 주변 소리로 보고 받아쓰지 않음");
                    return false;
                }
                earUsual[slot] = top > usual ? usual + (top - usual) * 0.7f : usual;   // 큰 소리 한 번에 다 올라가지는 않게
                earUsualAt[slot] = t;
            }
            pcm = CTT.Voice.EarCutter.TrimLead(pcm, 16000);
            return pcm.Length >= 4000;
        }

        /// <summary>받아쓰기는 한 번 → 모든 봇이 들은 것으로 기록 → 대답은 한 명</summary>
        IEnumerator TranscribeMasked(float[] pcm)
        {
            if (ServerDown) yield break;
            var sw = Stopwatch.StartNew(); string err = null; AsrResult r = null;
            yield return asr.Transcribe(pcm, x => r = x, e => err = e);
            if (err != null || r == null) yield break;
            string text = r.text != null ? r.text.Trim() : "";
            Debug.Log($"[BotVoice] (비교) 가면 소리 받아쓰기: \"{text}\"  ASR {sw.ElapsedMilliseconds}ms");
            var h = HeardMasked; if (h != null) h(text, sw.ElapsedMilliseconds);
        }

        IEnumerator Listen(int speakerSlot, PlayerState speaker, float[] pcm, bool raw, bool near)
        {
            string ch = near ? "가까이" : "무전";
            if (near && pcm != null && pcm.Length >= 8000) GlanceNear(speakerSlot, speaker);   // 받아쓰는 동안(약 0.5초)에도 가만있지 않게 — 옆에서 말소리(0.5초 이상)가 나면 일단 그쪽을 본다
            string text = null;   // null = 서버 없어서 못 알아들음
            long asrMs = 0;
            if (!ServerDown)
            {
                var sw = Stopwatch.StartNew();
                string err = null; AsrResult heard = null;
                yield return asr.Transcribe(pcm, r => heard = r, e => err = e);
                asrMs = sw.ElapsedMilliseconds;
                if (err != null) { l1 = "ASR 실패: " + Short(err); MarkServerDown("ASR", err); }
                else { ServerUp(); text = heard != null && heard.text != null ? heard.text.Trim() : ""; }
            }
            if (text != null)
            {
                LastHeardNear = near;
                lastMine = (near ? "[가까이] " : "[무전] ") + (raw ? "" : "(가면 소리) ") + $"슬롯 {speakerSlot} {(speaker.ActsAsThief ? "도둑 편" : "경찰 편")} "
                         + (text.Length > 0 ? "\"" + text + "\"" : "(받아쓴 말 없음)");
                lastResult = "생각 중…";
                if (raw) { var hr = HeardRaw; if (hr != null) hr(text, asrMs); }
                if (text.Length == 0) { Skip("받아쓴 말이 비어 있음 — 마이크 소리가 안 들어왔거나 너무 짧음"); yield break; }
                if (IsBotEcho(text, out string echoOf))
                {
                    Debug.Log($"[BotVoice] 슬롯 {speakerSlot} 받아쓰기 \"{text}\" = 방금 봇이 한 말이 스피커에서 마이크로 다시 들어온 것 — 무시");
                    Skip("스피커 되울림 (봇이 방금 한 말과 같음)");
                    yield break;
                }
                foreach (var b in All)
                    if (b.Active && (near ? b.HearsNearFrom(speakerSlot) : b.OnRadioWith(speaker)))
                        b.l1 = $"들음({ch}, 슬롯 {speakerSlot}{(raw ? ", 원래 목소리" : "")}): \"{text}\"  ASR {asrMs}ms";
                Debug.Log($"[BotVoice] 슬롯 {speakerSlot}({(speaker.ActsAsThief ? "도둑 편" : "경찰 편")}, {ch}{(raw ? ", 원래 목소리" : ", 가면 소리")}): \"{text}\"  ASR {asrMs}ms");
            }

            string why;
            BotVoice replier = near ? PickNearReplier(text, speaker, out why) : PickReplier(text, speaker, out why);
            if (replier != null && why != null && why.Contains("이름 불림")) called[speakerSlot] = new Partner { bot = replier, until = Time.realtimeSinceStartup + 30f };
            if (text != null && (near || speaker.radioChannel != PlayerState.RadioNone))
                AddRadio(text, speaker.radioChannel == PlayerState.RadioThief, speakerSlot, replier != null && !why.StartsWith("이름 없음") ? replier.Persona : "", near, SlotPos(speakerSlot));
            if (replier == null || text == null)
            {
                if (text == null)
                {
                    why = SpeechBackend.InGame ? "듣기 실패 → 못 알아들음 (" + InGameAsr.Describe + ")" : "서버 없음 → 못 알아들음";
                    lastMine = (near ? "[가까이] " : "[무전] ") + (SpeechBackend.InGame ? "(받아쓰기 실패)" : "(서버가 꺼져 있어 받아쓰기 못 함)");
                }
                Skip(why);
                yield break;
            }
            string note = replier.FollowCommand(text, speaker, speakerSlot, near, why);   // 지시면 행동 AI 에 넘긴다
            // 대답 채널: 가까이 들은 말 → 가까이. 무전이어도 말한 사람이 바로 옆이면 가까이 (옆 사람한테 무전으로 대답하진 않으니까)
            bool replyNear = near || replier.Within(speakerSlot, replier.cfg != null ? replier.cfg.radioDirectDist : 5f);
            if (near) note += " (방금 말은 무전이 아니라 바로 옆에서 직접 한 말.)";
            // 12/1: 번호로 불렸으면 LLM 도 그 번호가 자기인 줄 알게 (페르소나 이름만 알고 있어서 "4번이 누군데"가 나올 수 있다)
            bool calledStrong; int calledNum = CalledNumber(text, out calledStrong);
            bool numMe = calledNum > 0 && replier.body != null && calledNum == NumberOf(replier.body.State);
            if (numMe) note += $" (방금 말의 '{calledNum}번'은 나를 부른 것 — 내 머리 위 번호가 P{calledNum}.)";
            // 대면: 대답을 만드는 동안에도 걸음을 멈추고 말한 사람을 본다 (행동 AI "동료와 대화"). 지시를 받았으면 그 지시가 먼저다
            if (replier.goNow) replier.EndTalk();   // 12/1: 털라는 지시 → 서서 쳐다보지 않고 바로 간다
            else if (replyNear && replier.SameSide(speaker))
            {
                replier.Attend(speakerSlot, AttendThinkSec);
                if (LookReqRe.IsMatch(text))
                {
                    replier.talkLinger = LookReqLingerSec;
                    note += " (방금 동료가 자기 좀 보라고 해서 멈춰 서서 그 동료를 쳐다보는 중.)";
                }
                else if (numMe && calledStrong) replier.talkLinger = LookReqLingerSec;   // 번호로 콕 집어 불렀다 → 다음 말을 기다리며 조금 더 쳐다본다
            }
            // 모두에게 한 말("다들 들려?", "무전기 되는 사람")이면 들은 같은 편 봇들이 각자 대답한다 (11/25)
            bool group = !why.StartsWith("이름 불림") && IsGroupCall(text);
            if (group) note += " (다들 들으라고 한 말이다. 다른 동료도 각자 대답하니 너는 네 몫만 짧게.)";
            replier.StartCoroutine(replier.RespondWhenFree(speakerSlot, text, note, asrMs, why, replyNear));
            if (group) AlsoReply(replier, speaker, speakerSlot, text, asrMs, near);
        }

        // ── 여럿이 대답하기 ──
        // 사람들끼리는 "다들 들려?" 하면 여기저기서 한마디씩 한다. 줄 서서 차례로 말하지 않고 조금씩 어긋나며 겹치기도 한다.
        // 무전 규칙(쿨다운·1회 8초)은 봇마다 따로라 동시에 말할 수 있다. 대답 봇 한 명은 위에서 이미 정했고, 여기서는 나머지를 거든다.
        static readonly Regex GroupCheckRe = new Regex(
            @"((들리|들려|되는|있는|듣는|듣고\s*있는|살아\s*있는)\s*(사람|분|애))|((다|다들|전부|모두)\s*(잘\s*)?(들려|들리|있어|있냐|있지|모였|왔어|왔냐))|(누구\s*(있|없))|(대답\s*(좀\s*)?(해|하))");
        static readonly string[] GroupHints = { "한두 마디로 툭", "귀찮은 듯이", "장난스럽게", "되묻듯이 짧게", "반갑게", "하던 일 하면서 건성으로" };
        /// <summary>여럿이 거들 확률 — 확인("다 들려?")이 아닌 말(지시·잡담)에 대해. 확인은 들은 봇이 다 대답한다</summary>
        [Range(0f, 1f)] public float groupChimeChance = 0.6f;

        static bool IsGroupCall(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            foreach (var w in EveryoneWords) if (text.Contains(w)) return true;
            return GroupCheckRe.IsMatch(text);
        }

        static void AlsoReply(BotVoice first, PlayerState speaker, int speakerSlot, string text, long asrMs, bool near)
        {
            bool check = GroupCheckRe.IsMatch(text);
            int k = 0, start = UnityEngine.Random.Range(0, GroupHints.Length);
            foreach (var b in All)
            {
                if (b == first || !b.Active || !b.Connected || b.busy) continue;
                if (near ? !(b.SameSide(speaker) && b.HearsNearFrom(speakerSlot)) : !b.OnRadioWith(speaker)) continue;   // 무전은 같은 채널(무전기 있음)만 들린다
                if (!check && UnityEngine.Random.value > b.groupChimeChance) continue;
                string hint = GroupHints[(start + k) % GroupHints.Length];
                string note = " (다들 들으라고 한 말이고 다른 동료도 대답하는 중이다. 너도 네 몫으로 아주 짧게 한마디만 — " + hint + ". 남들이 할 법한 말과 똑같이 하지 마라. 묻지 않은 네 얘기(사는 곳·하는 일)는 꺼내지 마라.)";
                bool replyNear = near || b.Within(speakerSlot, b.cfg != null ? b.cfg.radioDirectDist : 5f);
                if (near) note += " (방금 말은 무전이 아니라 바로 옆에서 직접 한 말.)";
                float delay = 0.25f + 0.55f * k + UnityEngine.Random.Range(0f, 0.5f);   // 조금씩 어긋나게 — 말이 겹쳐도 된다
                if (replyNear) b.Attend(speakerSlot, delay + 6f);
                b.StartCoroutine(b.RespondAfter(delay, speakerSlot, text, note, asrMs, "다 같이 대답", replyNear));
                k++;
            }
        }

        IEnumerator RespondAfter(float delay, int speakerSlot, string heard, string note, long asrMs, string why, bool near)
        {
            yield return new WaitForSecondsRealtime(delay);
            if (busy || !Active) yield break;   // 그사이 다른 말을 시작했으면 빠진다
            yield return Respond(speakerSlot, heard, note, asrMs, why, near);
        }

        // ── 대면 반응 (발화 AI → 행동 AI, 11/25) ──
        // 옆에서 말을 걸었는데 봇이 하던 걸음을 그대로 걸으면 무시당하는 느낌이 난다 (말로는 대답해도).
        //   Glance: 옆에서 말소리가 나면 걸으면서 그쪽을 흘끗 본다 (알아듣기 전부터).
        //   Attend: 대답할 봇은 걸음을 멈추고 말한 사람을 본다 → 대답이 끝나고 몇 초 더 기다렸다가 하던 일로 돌아간다 (그사이 또 말하면 이어진다).
        // 손 작업(홀드) 중이거나 도망치는 중이면 행동 AI 가 알아서 미룬다 (OrderActions "동료와 대화").
        static readonly Regex LookReqRe = new Regex(@"쳐다\s*봐|(?<![가-힣])(나|날|여기|이쪽|저)\s*(좀\s*)?(봐|보라고|보고\s*말)");
        static readonly Regex AnyoneRe = new Regex(@"아무나|누가|누구|(^|[\s,.!?])(야|얘|저기|어이)([\s,.!?~]|$)");
        float talkLinger = TalkLingerSec;
        float lastSpeechSec;

        /// <summary>걸으면서 그 사람을 흘끗 본다 (sec 초)</summary>
        void Glance(int slot, float sec)
        {
            var c = bot != null ? bot.Context : null;
            if (c == null || slot < 0 || slot == Slot) return;
            c.GlanceSlot = slot;
            c.GlanceUntil = Mathf.Max(c.GlanceUntil, c.Now + sec);
        }

        /// <summary>걸음을 멈추고 그 사람을 본다 (지금부터 sec 초). shorten = 더 길게 잡혀 있어도 이 시간으로 줄인다 (대답이 끝난 뒤)</summary>
        void Attend(int slot, float sec, bool shorten = false)
        {
            var c = bot != null ? bot.Context : null;
            if (c == null || slot < 0 || slot == Slot) return;
            bool same = c.Talking && c.TalkSlot == slot;
            if (!c.Talking) c.BeforeTalk = Doing(c);
            float until = c.Now + sec;
            c.TalkUntil = same && !shorten ? Mathf.Max(c.TalkUntil, until) : until;
            c.TalkSlot = slot;
            if (!same) c.Rethink = true;   // 판단 주기를 기다리지 않고 바로 멈춘다
        }

        /// <summary>옆에서 사람이 말했다 → 알아듣기 전이라도 가까운 같은 편 봇은 그쪽을 본다</summary>
        static void GlanceNear(int speakerSlot, PlayerState speaker)
        {
            foreach (var b in All)
                if (b.Active && b.SameSide(speaker) && b.HearsNearFrom(speakerSlot) && (b.LookedAtBy(speakerSlot) >= 0f || b.Within(speakerSlot, GlanceDist)))
                    b.Glance(speakerSlot, 2.2f);
        }

        // ── 가까이(대면) 말: 위치·거리 ──
        static PlayerController SlotBody(int slot) { var m = MatchManager.Instance; return m != null ? m.Controller(slot) : null; }
        static Vector3 SlotPos(int slot) { var pc = SlotBody(slot); return pc != null ? pc.transform.position : Vector3.zero; }
        Vector3 Pos { get { return body.transform.position; } }
        float DistTo(Vector3 p) { Vector3 d = p - Pos; d.y = 0f; return d.magnitude; }
        bool HearsNearAt(Vector3 p) { return cfg != null && cfg.HearsNear(DistTo(p)); }
        /// <summary>이 슬롯 사람이 가까이 말하면 이 봇이 알아들을 만큼 들리는가</summary>
        public bool HearsNearFrom(int slot) { var pc = SlotBody(slot); return pc != null && body != null && HearsNearAt(pc.transform.position); }
        bool Within(int slot, float dist) { var pc = SlotBody(slot); return pc != null && body != null && DistTo(pc.transform.position) <= dist; }
        static bool AnyBotHears(int slot) { foreach (var b in All) if (b.Active && b.HearsNearFrom(slot)) return true; return false; }

        /// <summary>근처(10m)의 같은 편 사람 (봇이 아닌 플레이어). 먼저 말하기를 가까이로 할지 정한다</summary>
        PlayerState NearTeamHuman()
        {
            var m = MatchManager.Instance;
            if (m == null || m.Controllers == null || body == null) return null;
            foreach (var pc in m.Controllers)
            {
                if (pc == null || pc == body || pc.State == null) continue;
                bool human = pc.IsLocal || !pc.State.isBot;
                if (human && SameSide(pc.State) && DistTo(pc.transform.position) <= NearTalkDist && HearsNearAt(pc.transform.position)) return pc.State;
            }
            return null;
        }

        /// <summary>말한 사람이 이 봇을 바라보고 있나 (수평 각도·거리). 0 이상 = 각도(작을수록 정면), -1 = 아님</summary>
        float LookedAtBy(int slot)
        {
            var pc = SlotBody(slot);
            if (pc == null || body == null) return -1f;
            Vector3 to = Pos - pc.transform.position; to.y = 0f;
            if (to.magnitude > LookDist || to.magnitude < 0.01f) return to.magnitude < 0.01f ? 0f : -1f;
            Vector3 fwd = pc.transform.forward; fwd.y = 0f;
            float ang = Vector3.Angle(fwd, to);
            return ang <= LookAngle ? ang : -1f;
        }

        /// <summary>가까이 말에 대답할 봇: 들리는 거리 안의 같은 편 중 바라보는 봇 → 이름 → 이어서 → 혼자 있거나 아주 가까운 봇. 누구한테 한 말인지 모르면 아무도</summary>
        static BotVoice PickNearReplier(string text, PlayerState speaker, out string why)
        {
            if (speaker == null) { why = "말한 사람 모름"; return null; }
            int slot = speaker.slot;
            var cands = new List<BotVoice>();
            foreach (var b in All) if (b.Active && b.Connected && b.SameSide(speaker) && b.HearsNearFrom(slot)) cands.Add(b);
            if (!string.IsNullOrEmpty(text))
                foreach (var b in All)
                {
                    if (!b.Active || !b.CalledBy(text)) continue;
                    if (!b.SameSide(speaker)) { why = $"{b.Persona}은(는) 상대 편 → 대답 안 함"; return null; }
                    if (!cands.Contains(b)) { why = $"{b.Persona}은(는) 멀어서 못 들음 — 무전(V)으로 불러야 함"; return null; }
                    why = b.busy ? $"가까이·이름 불림({b.Persona}, 하던 말 끝나고)" : $"가까이·이름 불림({b.Persona})";
                    return b;
                }
            // 12/1: 번호로 부름 ("4번!") → 그 번호를 배정받은 봇. "3번 잡아"·"4번 구해줘"의 번호는 부르는 게 아니라 대상이라 뺀다 ("4번아 쟤 잡아"는 부르는 것)
            bool strongNum; int num = CalledNumber(text, out strongNum);
            if (num > 0 && (strongNum || !(ChaseRe.IsMatch(text) || RescueRe.IsMatch(text))))
            {
                int nslot; BotVoice nb = NumberedBot(num, speaker, out nslot);
                if (nb != null && cands.Contains(nb))
                {
                    why = nb.busy ? $"가까이·이름 불림({num}번 = {nb.Persona}, 하던 말 끝나고)" : $"가까이·이름 불림({num}번 = {nb.Persona})";
                    return nb;
                }
                if (strongNum && nslot != slot)   // 콕 집어 불렀는데 그 번호가 못 듣거나 봇이 아니다 → 다른 봇이 대신 대답하지 않는다
                {
                    why = nb != null ? $"{num}번({nb.Persona})은 멀어서 못 들음 — 무전(V)으로 불러야 함" : $"{num}번을 불렀는데 같은 편 봇이 아님(사람·상대 편·없는 번호) → 봇은 대답 안 함";
                    return null;
                }
            }
            if (cands.Count == 0) { why = "가까이 말 — 들리는 거리에 같은 편 봇 없음"; return null; }
            BotVoice looked = null; float best = 999f;
            foreach (var b in cands) { float a = b.LookedAtBy(slot); if (a >= 0f && a < best) { best = a; looked = b; } }
            if (looked != null) { why = $"가까이·바라봄({looked.Persona}, {best:0}°)"; return looked; }
            Partner pt;
            if (partners.TryGetValue(slot, out pt) && pt.bot != null && Time.realtimeSinceStartup < pt.until && cands.Contains(pt.bot) && !pt.bot.busy)
            {
                why = $"가까이·대화 이어감({pt.bot.Persona})";
                return pt.bot;
            }
            var free = cands.FindAll(b => !b.busy);
            if (free.Count == 0) { why = "가까이 — 근처 봇이 다 바쁨"; return null; }
            BotVoice nearest = null; float nd = 999f;
            foreach (var b in free) { float d = b.DistTo(SlotPos(slot)); if (d < nd) { nd = d; nearest = b; } }
            if (cands.Count == 1 && nd <= AloneDist) { why = $"가까이·옆에 혼자({nearest.Persona}, {nd:0}m)"; return nearest; }
            if (nd <= NearestTalkDist) { why = $"가까이·제일 가까움({nearest.Persona}, {nd:0}m)"; return nearest; }
            if (!string.IsNullOrEmpty(text) && AnyoneRe.IsMatch(text)) { why = $"가까이·아무나 부름 → 제일 가까움({nearest.Persona}, {nd:0}m)"; return nearest; }
            why = "가까이 — 누구한테 한 말인지 모름 (봇을 보고 말하거나 이름을 부르기)";
            return null;
        }

        /// <summary>대답할 봇 하나: 이름 → 방금 대화하던 봇 → 같은 편 중 지금 무전 가능한 봇 → 같은 편 아무나(쿨다운 끝나면 대답)</summary>
        static BotVoice PickReplier(string text, PlayerState speaker, out string why)
        {
            if (speaker == null) { why = "말한 사람 모름"; return null; }
            if (!string.IsNullOrEmpty(text))
                foreach (var b in All)
                {
                    if (!b.Active || !b.CalledBy(text)) continue;
                    if (!b.OnRadioWith(speaker)) { why = $"{b.Persona}은(는) 같은 무전 채널이 아님(상대 편이거나 무전기 없음) → 못 들어서 아무도 대답 안 함"; return null; }
                    if (!b.Connected) { why = $"{b.Persona} 무전 연결 안 됨"; return null; }
                    why = b.busy ? $"이름 불림({b.Persona}, 하던 말 끝나고)" : $"이름 불림({b.Persona})";
                    return b;   // 바쁘면 RespondWhenFree 가 먼저 말하기를 접거나 끝날 때까지 기다린다
                }
            // 12/1: 무전에서도 번호로 부르면 그 번호 봇이 대답한다
            bool strongNum; int num = CalledNumber(text, out strongNum);
            if (num > 0 && (strongNum || !(ChaseRe.IsMatch(text) || RescueRe.IsMatch(text))))
            {
                int nslot; BotVoice nb = NumberedBot(num, speaker, out nslot);
                if (nb != null && nb.Connected && nb.OnRadioWith(speaker))
                {
                    why = nb.busy ? $"이름 불림({num}번 = {nb.Persona}, 하던 말 끝나고)" : $"이름 불림({num}번 = {nb.Persona})";
                    return nb;
                }
                if (strongNum && nslot != speaker.slot)
                {
                    why = $"{num}번을 불렀는데 같은 무전 채널의 봇이 아님(사람·상대 편·없는 번호) → 봇은 대답 안 함";
                    return null;
                }
            }
            Partner pt;
            if (partners.TryGetValue(speaker.slot, out pt) && pt.bot != null && Time.realtimeSinceStartup < pt.until
                && pt.bot.Active && pt.bot.Connected && !pt.bot.busy && pt.bot.OnRadioWith(speaker))
            {
                why = $"대화 이어감({pt.bot.Persona})";
                return pt.bot;
            }
            var same = new List<BotVoice>();
            foreach (var b in All) if (b.Active && b.Connected && !b.busy && b.OnRadioWith(speaker)) same.Add(b);
            if (same.Count == 0) { why = "같은 무전 채널의 봇이 없거나 다들 바쁨"; return null; }
            var p = Policy;
            var ready = same.FindAll(b => { string r; return p == null || p.CanTransmit(b.Slot, Now, out r); });
            var pool = ready.Count > 0 ? ready : same;
            var pick = pool[UnityEngine.Random.Range(0, pool.Count)];
            why = $"이름 없음 → {pick.Persona}";
            return pick;
        }

        public string RoleLabel
        {
            get
            {
                var st = body != null ? body.State : null;
                if (st == null) return "";
                if (st.role == Role.Undercover) return st.revealed ? "경찰(드러난 잠입)" : "잠입경찰";
                return st.role == Role.Police ? "경찰" : "도둑";
            }
        }

        bool SameSide(PlayerState other) { return other != null && body.State.ActsAsThief == other.ActsAsThief; }
        /// <summary>무전이 서로 들리는가 (11/25): 둘 다 무전기가 있고 같은 채널. 도둑·잠입 경찰은 상점에서 무전기를 사야 한다</summary>
        bool OnRadioWith(PlayerState other) { return other != null && body.State.radioChannel != PlayerState.RadioNone && body.State.radioChannel == other.radioChannel; }
        public bool IsSameSideAs(PlayerState other) { return SameSide(other); }

        // 받아쓰기가 이름을 자주 틀린다 ("수아야" → "뭐야"·"소아야") → 비슷하게 들리는 것도 받아 준다
        static readonly Dictionary<string, string[]> NameAliases = new Dictionary<string, string[]>
        {
            { "민수", new[] { "민수", "민서", "민주" } },
            { "지훈", new[] { "지훈", "지운", "지헌", "지혼" } },
            { "수아", new[] { "수아", "소아", "수와", "수하" } },
            { "예린", new[] { "예린", "애린", "예림", "예리나" } },
        };
        bool CalledBy(string text)
        {
            string[] names;
            if (!NameAliases.TryGetValue(Persona, out names)) names = new[] { Persona };
            foreach (var n in names) if (n.Length > 0 && text.Contains(n)) return true;
            return false;
        }

        // ── 12/1: 머리 위 번호로 부르기 ("4번!", "야 4번", "4번아 따라와") ──
        // 판 동안 보이는 이름은 P1~P5 다 (판마다 무작위 배정 — MatchManager.AssignTags, PlayerState.displayName). 사람들은 봇의 페르소나 이름을 모르니 번호로 부른다.
        //   → 그 번호를 배정받은 봇이 대답하고 말한 사람을 쳐다본다 (이름이 불린 것과 같은 취급). 번호는 슬롯 순서가 아니라 배정된 번호로 찾는다.
        static readonly Regex NumDigitRe = new Regex(@"(?<![0-9])([1-9])\s*번(?!\s*째)");
        static readonly Regex NumWordRe = new Regex(@"(?<![가-힣])(일|삼|사|오|육|칠|팔|구)\s?번(?!\s*째)|(?<![가-힣])(이)번(?=(아|야)(?![가-힣]))");
        // 번호 바로 뒤에 붙으면 부르는 말이 아니라 그 사람 얘기거나 횟수 ("4번이 경찰이야", "2번만 더", "나 4번이야")
        static readonly Regex NumAboutRe = new Regex(@"^((이|가|은|는|을|를|의|한테|에게|이랑|랑|하고|씩|만|이나|밖에|쯤|정도)(?=$|[\s,.!?~])|\s*더(?=$|[\s,.!?~])|이야|이다|임|인데|이네|이잖아|입니다|이에요|이지|인가|일걸)");
        // "4번아"를 받아쓰기가 "4번안"·"4번앙"으로 쓰기도 한다 (에디터 시험) → 말 끝에 붙은 것만 부르는 말로 본다 ("4번 안 왔어"는 아님)
        static readonly Regex NumVocRe = new Regex(@"^\s*(아|야)(?=$|[\s,.!?~])|^(안|앙)[\s.!?~]*$");
        static readonly Regex NumBareRe = new Regex(@"([1-9]\s*번|(일|이|삼|사|오|육|칠|팔|구)\s?번)\s*(아|야)?|어이|저기|야|어|얘|[\s,.!?~]");
        static readonly Regex NumCallStripRe = new Regex(@"^((야|어이|어|저기|얘)[\s,!]+)?([1-9]\s*번|(일|삼|사|오|육|칠|팔|구)\s?번|이번(?=아|야))\s*(아|야|안$|앙$)?(?=$|[\s,!?.~])|[\s,]+([1-9]\s*번|(일|삼|사|오|육|칠|팔|구)\s?번)\s*(아|야)?$");
        const string NumWords = "일이삼사오육칠팔구";

        /// <summary>말에서 부른 번호 (없으면 0). strong = "4번아"처럼 부르는 꼴이거나 번호만 부른 말 ("4번!", "야 4번")</summary>
        public static int CalledNumber(string text, out bool strong)
        {
            strong = false;
            if (string.IsNullOrEmpty(text)) return 0;
            int idx = -1, end = 0, num = 0;
            foreach (Match mt in NumDigitRe.Matches(text))
            {
                if (NumAboutRe.IsMatch(text.Substring(mt.Index + mt.Length))) continue;
                if (idx < 0 || mt.Index < idx) { idx = mt.Index; end = mt.Index + mt.Length; num = mt.Groups[1].Value[0] - '0'; }
            }
            foreach (Match mt in NumWordRe.Matches(text))
            {
                if (NumAboutRe.IsMatch(text.Substring(mt.Index + mt.Length))) continue;
                string w = mt.Groups[1].Success ? mt.Groups[1].Value : mt.Groups[2].Value;
                if (idx < 0 || mt.Index < idx) { idx = mt.Index; end = mt.Index + mt.Length; num = NumWords.IndexOf(w[0]) + 1; }
            }
            if (num <= 0) return 0;
            strong = NumVocRe.IsMatch(text.Substring(end)) || NumBareRe.Replace(text, "").Length == 0;
            return num;
        }

        /// <summary>번호 조각("야 4번아", "사번")이 가리키는 번호</summary>
        static int NumOfToken(string token)
        {
            int i = token.IndexOf('번') - 1;
            while (i >= 0 && token[i] == ' ') i--;
            if (i < 0) return 0;
            char c = token[i];
            return c >= '1' && c <= '9' ? c - '0' : NumWords.IndexOf(c) + 1;
        }

        /// <summary>그 사람의 머리 위 번호 (P4 → 4). displayName 이 P번호 꼴이 아니면 슬롯 순서</summary>
        static int NumberOf(PlayerState p)
        {
            if (p == null) return 0;
            string d = p.displayName ?? "";
            int i = d.Length;
            while (i > 0 && char.IsDigit(d[i - 1])) i--;
            int v;
            return i < d.Length && int.TryParse(d.Substring(i), out v) ? v : p.slot + 1;
        }

        /// <summary>머리 위 번호 → 슬롯 (없으면 -1)</summary>
        static int SlotOfNumber(int n)
        {
            var m = MatchManager.Instance;
            if (n <= 0 || m == null || m.State == null || m.State.players == null) return -1;
            foreach (var p in m.State.players) if (p != null && NumberOf(p) == n) return p.slot;
            return -1;
        }

        /// <summary>그 번호를 배정받은 같은 편 봇 (없으면 null). slot = 그 번호의 자리 (없는 번호면 -1)</summary>
        static BotVoice NumberedBot(int num, PlayerState speaker, out int slot)
        {
            slot = SlotOfNumber(num);
            if (slot < 0 || speaker == null || slot == speaker.slot) return null;
            foreach (var b in All) if (b.Active && b.Slot == slot && b.SameSide(speaker)) return b;
            return null;
        }

        /// <summary>내 번호만 부른 말인가 ("4번!", "야 4번", "4번아") → 바로 "왜?" 하고 쳐다본다</summary>
        bool NumCalledBare(string heard)
        {
            bool strong;
            int n = CalledNumber(heard, out strong);
            return n > 0 && strong && body != null && n == NumberOf(body.State) && Bare(heard).Length == 0;
        }
        static readonly string[] SayCalled = { "왜", "응?", "어 왜", "왜 불러", "어?" };

        // ── 말로 한 지시 → 행동 AI (11/18) ──
        // 받아쓴 말에서 지시를 알아들으면 BotContext.Order 에 넣는다 → 행동 AI 의 "동료 지시" 행동(OrderActions)이 그대로 움직인다.
        // 질문·서술("은행 가?", "은행 가는 중")은 지시가 아니다 → 동사 뒤가 문장 끝·문장부호·요/라/줘일 때만 지시로 본다.
        // "경찰이 은행으로 와"처럼 주어가 경찰이면 알림이지 지시가 아니다.
        const string End = @"(?=$|[\s.!,~]|요|라)";
        const string NotCop = @"(?<!경찰(이|들이|들)?\s*(지금\s*|또\s*)?)";
        // "은행으로 와" / "다들 박물관 쪽으로 모여" / "아지트로 튀어" / "은행에서 만나" / "은행 털러 가자"
        const string ComeRe = @"\s*(으로|로|쪽으로|쪽|앞으로|에서|에)?\s*(털러\s*|훔치러\s*|가서\s*)?(빨리\s*|얼른\s*|다들\s*|다\s*같이\s*|같이\s*|다\s*|좀\s*)?(와줘|와라|와봐|와|오세요|모여|모이자|집합|가자|가|튀어|붙어|만나자|만나|보자|복귀|돌아와)" + End;
        static readonly Regex CancelRe = new Regex(@"그만\s*(따라와|따라와도\s*돼|와도\s*돼|해도\s*돼|해)|이제\s*됐어|됐어\s*각자|각자\s*(해|하자|움직여|하던|흩어|알아서)|하던\s*(거|일)\s*(해|계속)|흩어져|흩어지자|알아서\s*(해|움직여)|안\s*와도\s*돼|오지\s*마");
        static readonly Regex WaitRe = new Regex(@"기다려|멈춰|거기\s*(있어|서\s*있어|가만히|그대로\s*있어)|가만히\s*있어|대기해|가지\s*마");
        // 11/25 v2 — 새 지시: 망 봐 줘(Watch) · 숨어(Hide) · 구해 줘(Rescue, 말한 사람이 잡혀 있을 때) · 흩어져(각자 다른 거점으로)
        static readonly Regex WatchRe = new Regex(@"망\s*(좀\s*)?(봐|봐줘|봐라|보고\s*있어|볼래|서\s*줘|서)|경찰\s*(오나|오는지|오면)\s*(좀\s*)?(봐|보고|알려)|감시\s*(좀\s*)?(해|해줘)|지켜\s*(봐|봐줘|줘|라)|지키고\s*(있어|있어라|있어줘|서\s*있어)");
        static readonly Regex HideRe = new Regex(@"숨어|숨자|숨어라|피해" + End + @"|피하자|도망\s*(가|쳐|치자|가자)" + End + @"|(?<!\S\s*(으로|로)\s*)튀어" + End);
        static readonly Regex RescueRe = new Regex(@"구해\s*(줘|주세요|줄래)|(?<!장물\s*)(구하러|꺼내러)\s*(유치장\s*(으로|에|쪽으로)?\s*)?(가자|가|와)|꺼내\s*(줘|주세요)|살려\s*(줘|주세요)|풀어\s*(줘|주세요)|수갑\s*(좀\s*)?풀|탈옥\s*(좀\s*)?(시켜|도와)|유치장\s*(문\s*)?(좀\s*)?(열어|따)|유치장\s*문\s*(좀\s*)?(열|따)");
        static readonly Regex ScatterRe = new Regex(@"흩어(져|지자|져라|져서)|따로\s*(따로\s*)?(가|움직|다니|털)|각자\s*흩어");
        static readonly Regex FollowRe = new Regex(@"따라\s*(와줘|와라|와|오세요|붙어)" + End + @"|같이\s*(가자|움직이자|다니자)|붙어\s*다니자|내\s*옆에\s*(붙어|있어)");
        static readonly Regex ComeHereRe = new Regex(NotCop + @"(이리로?|일로|일루|여기로?|요기로?|이쪽으로?|내\s*쪽으로?|나한테로?|내\s*옆으로|내\s*위치로|나\s*있는\s*(데|곳)으로?)\s*(좀\s*|빨리\s*|얼른\s*|당장\s*)?(와줘|와봐|와라|와요|와|오세요|오셈)" + End
                                                    + @"|도와\s*(줘|주세요|줄래|줄\s*수)|살려\s*(줘|주세요)|구해\s*줘|꺼내\s*줘|" + NotCop + @"(빨리|얼른|당장)\s*와" + End + @"|와\s*줘" + End
                                                    // 문장 끝 "와"만 있는 말 ("예린아 와", "다들 좀 와봐") — "거의 다 와"·"경찰 와"는 빼고
                                                    + @"|(?<!거의\s*다\s*)" + NotCop + @"(와봐|와줘|와라|와요|와|오세요|오셈)\s*[.!~]*\s*$");
        static readonly string[] EveryoneWords = { "다들", "모두", "전부", "다 같이", "다같이", "얘들아", "애들아", "여러분", "전원" };
        // "경찰이 은행으로 와", "경찰 일로 와", "경찰 따라와" = 경찰이 온다는 알림 (지시 아님). "경찰서"는 장소라 뺀다
        static readonly Regex CopComingRe = new Regex(@"경찰(?!서)(이|들이|들)?\s*(지금\s*|또\s*|빨리\s*)?(\S{1,4}\s*)?(으로|로|쪽으로)?\s*(와|온다|오고|옴|가|따라)");

        // "박물관 가서 장물 좀 훔쳐와" / "은행 좀 털어 와" / "박물관에서 그림 가져와줘" — 심부름 (11/25).
        // 끝의 "와"를 "이리 와"로 알아듣던 것을 막으려고 지시보다 먼저 본다
        static readonly Regex StealVerbRe = new Regex(@"(훔쳐|털어|가져|챙겨|쓸어|주워|들고)\s*(다\s*)?(와줘|와라|와봐|와|오라고|오라|올래|줘|주라|줄래|주세요|봐)"
                                                    // 11/27: "은행 가서 장물 훔쳐", "박물관 털어", "금고 털고 와", "장물 좀 챙겨"
                                                    + @"|(훔쳐|털어)(라|줘|봐|요)?(?=$|[\s.!~,])|(털|훔치)\s*고\s*(와|오)|(털|훔치)러\s*가(라|봐)?(?=$|[\s.!~,])|장물\s*(좀\s*)?(챙겨|훔쳐|털어)");
        // ── 11/27 새 지시 ──
        // "뒤에 차 온다 비켜", "차 조심", "인도로 올라가" → 보도로 비키기 (숨어·피해보다 먼저 본다: "차 피해")
        static readonly Regex DodgeRe = new Regex(@"(차|트럭|버스|택시|자동차)\s*(가|이)?\s*(와|온다|옴|오고|오잖|들어온다|들어와|지나간다|달려)|비켜|차\s*(조심|피해)|인도\s*(로|에)?\s*(올라|가|붙|들어)|(길|도로|차도)\s*(에서|밖으로)\s*(나와|비켜|빠져|나가)");
        // "은행 지켜", "유치장 좀 지키고 있어", "박물관 막아" → 그 구역 지키기 (구역 이름 뒤에 붙는다)
        const string GuardTail = @"\s*(을|를|좀|쪽|쪽을|앞|앞을|앞에서|에서)?\s*(좀\s*)?(지켜|지키고|지키자|막아|막고|경비)";
        // "장물 아지트에 넣어", "제출해", "그거 갖다 놔" → 들고 있는 장물 제출
        static readonly Regex DepositRe = new Regex(@"(장물|그거|그것|이거|물건).{0,10}(넣어|넣고\s*(와|오)|넣으러|갖다\s*(놔|놓|넣)|제출|팔아|팔고)|아지트\s*(에|로)?\s*(가서\s*)?(넣어|넣고|갖다|제출)|제출\s*(해|하고|하러|좀|부터)");
        // "연막탄 사 와", "무전기 좀 사", "상점 가서 후추 사줘" → 그 물건 사기 (물건 이름이 있어야)
        static readonly Regex BuyRe = new Regex(@"사\s*(와|와줘|와라|오|줘|줄래|라|놔|놓|둬|가)(?=$|[\s.!~,요])|사\s*$|사고\s*(와|오)|구매|사\s+(?=좀|빨리|얼른)|사서\s*(와|오|갖다)");
        // ── 11/27 v2: 하지 말라는 말 ("지금 중급 털지 마", "아지트 가지 마", "그만 털어", "중급 말고 하급 털어", "그거 하지 마") ──
        // "걱정하지 마"·"신경 쓰지 마" 같은 말은 금지가 아니다 → '하지'는 앞에 다른 글자가 붙지 않은 것만, '쓰지'는 넣지 않는다
        static readonly Regex NegRe = new Regex(@"((?<![가-힣])하지|털지|훔치지|(?<![가-힣])가지|들어가지|줍지|주우지|넣지|제출하지|사지|열지|따지|구하지|구하러\s*(가|오)지|꺼내러\s*(가|오)지|꺼내지|풀지|때리지|싸우지|치지|쫓지|잡지|쏘지|건드리지|돌지)\s*(좀\s*)?(마|말아|말라고|마라|마요|말고|말자)(?=$|[\s.!~,?]|봐|줘|라|요)"
                                                + @"|그만\s*(털|훔치|훔쳐|주워|싸워|때려|쫓아|해|하고|하자|좀)|(?<w>\S+)\s*말고(?=\s)");
        static readonly Regex UnbanRe = new Regex(@"(이제|다시|그냥|괜찮으니까|괜찮아)\s*(\S+\s*){0,2}(해도|털어도|가도|사도|열어도|주워도|넣어도|쫓아도|싸워도)\s*(돼|된다|됨|괜찮)|마음대로\s*해|(이제|다시)\s*(털어|해|가|주워|쫓아)(?=$|[\s.!~,])");
        static readonly Regex AlwaysRe = new Regex(@"절대|계속|앞으로|이번\s*판|끝까지");

        /// <summary>말 → 금지 종류 (없으면 null)</summary>
        public static string BanKeyFromWords(string t)
        {
            if (string.IsNullOrEmpty(t)) return null;
            if (Regex.IsMatch(t, @"중급|잠긴\s*방|락픽|따지")) return "mid";
            if (Regex.IsMatch(t, @"하급|상자")) return "low";
            if (Regex.IsMatch(t, @"상급|금고|카드키")) return "high";
            if (Regex.IsMatch(t, @"줍|주우|주워|떨어진")) return "pickup";
            if (Regex.IsMatch(t, @"넣|제출")) return "submit";
            if (Regex.IsMatch(t, @"상점|사지|사러")) return "shop";
            if (Regex.IsMatch(t, @"유치장")) return "jail";
            if (Regex.IsMatch(t, @"구하|구출|꺼내|풀지|풀어")) return "rescue";
            if (Regex.IsMatch(t, @"때리|싸우|치지|공격|건드리")) return "fight";
            if (Regex.IsMatch(t, @"테이저|쏘")) return "taser";
            if (Regex.IsMatch(t, @"쫓|추격|잡지")) return "chase";
            if (Regex.IsMatch(t, @"시민")) return "citizen";
            if (Regex.IsMatch(t, @"장물|털|훔치|훔쳐")) return "steal";
            return null;
        }

        /// <summary>
        /// 하지 말라는 말 고르기 (테스트용으로 공개). 반환: 금지 종류 / "zone"(가지 말라는 구역 → avoid) / "current"(지금 하는 일) / null(금지 말 아님).
        /// rest = 금지 말 뒤에 이어진 말 ("중급 말고 하급 털어" → "하급 털어") — 지시로 따로 본다
        /// </summary>
        public static string ParseBan(string text, IEnumerable<ZoneDefinition> zones, out ZoneDefinition avoid, out string rest)
        {
            avoid = null; rest = text ?? "";
            if (string.IsNullOrEmpty(text)) return null;
            var m = NegRe.Match(text);
            if (!m.Success) return null;
            string head = text.Substring(0, m.Index + m.Length);
            rest = text.Substring(m.Index + m.Length).Trim(' ', ',', '.', '!', '~');
            bool alt = m.Groups["w"].Success;   // "A 말고 ..."
            bool goNeg = Regex.IsMatch(m.Value, @"^(가지|들어가지|돌지|털지|훔치지)");
            // 구역 + 가지 마 / 털지 마 / 말고 → 그 구역을 피한다 ("아지트 가지 마 경찰 있어", "은행 털지 마", "은행 말고 박물관 가")
            if (zones != null && (goNeg || alt))
                foreach (var z in zones)
                    if (z != null && !string.IsNullOrEmpty(z.displayName) && head.Contains(z.displayName)) { avoid = z; return "zone"; }
            string key = BanKeyFromWords(alt ? m.Groups["w"].Value : head);
            if (key != null) return key;
            if (Regex.IsMatch(m.Value, @"^(가지|들어가지|돌지)")) { rest = text; return null; }   // "가지 마" (구역 없이) = 기다려 (지시로)
            if (alt && !Regex.IsMatch(m.Groups["w"].Value, @"^(그거|그건|이거|이건|지금|하던)")) { rest = text; return null; }   // "너 말고 수아가 가" 같은 말
            return "current";   // "그만해", "그거 하지 마", "그거 말고" → 지금 하는 일
        }

        static string BanText(string key)
        {
            switch (key)
            {
                case "steal": return "장물 털기"; case "mid": return "중급 장물(잠긴 방) 털기"; case "low": return "하급 장물(상자) 털기"; case "high": return "금고(상급 장물) 털기";
                case "pickup": return "떨어진 장물 줍기"; case "submit": return "장물 제출"; case "shop": return "상점 가기"; case "rescue": return "잡힌 동료 구하기";
                case "jail": return "유치장 열기"; case "fight": return "싸우기"; case "taser": return "테이저 쏘기"; case "chase": return "도둑 쫓기"; case "arrest": return "체포";
                case "recover": return "장물 회수"; case "citizen": return "시민 돕기";
            }
            return key;
        }

        static readonly string[] AckBanSteal = { "ㅇㅋ 안 털게", "알았어 그만 털게", "ㅇㅋ 손 뗄게" };
        static readonly string[] AckBanStop = { "ㅇㅋ 그만할게", "알았어 멈춤", "ㅇㅋ 안 할게" };
        static readonly string[] AckUnban = { "ㅇㅋ 다시 할게", "알았어", "오케이" };
        static string[] BanAck(string key, ZoneDefinition avoid)
        {
            switch (key)
            {
                case "steal": case "mid": case "low": case "high": return AckBanSteal;
                case "pickup": return new[] { "ㅇㅋ 안 주울게", "알았어 냅둘게" };
                case "submit": return new[] { "ㅇㅋ 아직 안 넣을게", "알았어 들고 있을게" };
                case "shop": return new[] { "ㅇㅋ 상점 안 감", "알았어 안 살게" };
                case "rescue": case "jail": return new[] { "ㅇㅋ 안 갈게", "알았어 그쪽 안 감" };
                case "fight": return new[] { "ㅇㅋ 안 싸울게", "알았어 안 때림" };
                case "taser": return new[] { "ㅇㅋ 안 쏠게", "알았어 안 쏨" };
                case "chase": return new[] { "ㅇㅋ 안 쫓을게", "알았어 놔둘게" };
                case "zone": return avoid != null ? new[] { "ㅇㅋ " + avoid.displayName + " 안 감", "알았어 거기 안 갈게" } : new[] { "ㅇㅋ 안 갈게" };
            }
            return AckBanStop;
        }

        static readonly KeyValuePair<string, ItemId>[] ItemWords =
        {
            new KeyValuePair<string, ItemId>("무전기", ItemId.Radio), new KeyValuePair<string, ItemId>("연막", ItemId.SmokeGrenade),
            new KeyValuePair<string, ItemId>("후추", ItemId.PepperSpray), new KeyValuePair<string, ItemId>("스프레이", ItemId.PepperSpray),
            new KeyValuePair<string, ItemId>("개구멍", ItemId.HoleTunnel), new KeyValuePair<string, ItemId>("각목", ItemId.Plank), new KeyValuePair<string, ItemId>("목각", ItemId.Plank),
            new KeyValuePair<string, ItemId>("망치", ItemId.Hammer), new KeyValuePair<string, ItemId>("빠루", ItemId.Crowbar),
            new KeyValuePair<string, ItemId>("쇠지렛대", ItemId.Crowbar), new KeyValuePair<string, ItemId>("무기", ItemId.Crowbar),
        };
        static string ItemName(ItemId id)
        {
            switch (id)
            {
                case ItemId.Radio: return "무전기"; case ItemId.SmokeGrenade: return "연막탄"; case ItemId.PepperSpray: return "후추 스프레이";
                case ItemId.HoleTunnel: return "개구멍"; case ItemId.Plank: return "각목"; case ItemId.Hammer: return "망치"; case ItemId.Crowbar: return "빠루";
            }
            return "그거";
        }
        public static ItemId ParseItem(string text)
        {
            if (string.IsNullOrEmpty(text)) return ItemId.None;
            foreach (var kv in ItemWords) if (text.Contains(kv.Key)) return kv.Value;
            return ItemId.None;
        }
        // (경찰) "저 도둑 잡아", "쟤 쫓아", "3번 잡아" → 그 도둑 추격
        static readonly Regex ChaseRe = new Regex(@"(잡아|쫓아|따라가|덮쳐|체포해|수갑\s*채워)(라|줘|봐)?(?=$|[\s.!~,요])|(도둑|저\s*(놈|새끼|사람|애|녀석)|쟤|걔)\S{0,2}\s*(좀\s*)?(잡|쫓|막아|때려)");
        static readonly Regex NumberSlotRe = new Regex(@"([1-5])\s*번");
        /// <summary>어디 가서 뭘 가져오라는 부탁인가 (테스트용으로 공개). zone = 말에 나온 구역 (없으면 null)</summary>
        public static bool ParseErrand(string text, IEnumerable<ZoneDefinition> zones, out ZoneDefinition zone)
        {
            zone = null;
            if (string.IsNullOrEmpty(text) || !StealVerbRe.IsMatch(text) || CopComingRe.IsMatch(text)) return false;
            if (zones != null)
                foreach (var z in zones)
                    if (z != null && !string.IsNullOrEmpty(z.displayName) && text.Contains(z.displayName)) { zone = z; break; }
            return true;
        }

        // ── 12/1: 장물 나눠 털기 ("은행 가서 너가 오른쪽 장물 털고 내가 왼쪽 장물 털게") ──
        // 그 구역으로 털러 가되(Steal) 내가 맡은 쪽 장물만 턴다. 오른쪽·왼쪽은 그 건물 입구로 들어가면서 본 방향 (말할 때는 보통 봇을 쳐다보고 있어서 말한 사람의 시선은 기준으로 못 쓴다).
        const string SideW = @"(오른쪽|오른편|우측|왼쪽|왼편|좌측)(?!에(?!\s*있는))";   // "오른쪽에 경찰"은 위치 얘기
        static readonly Regex SideYouRe = new Regex(@"(?<![가-힣])(너|넌|니|네)(는|가|도)?\s*" + SideW);
        static readonly Regex SideMeRe = new Regex(@"(?<![가-힣])(나|난|내|저|제)(는|가|도)?\s*" + SideW);
        static readonly Regex SideCmdRe = new Regex(SideW + @"\s*(에\s*있는\s*)?(장물|거|꺼|것|상자|방|금고)?\s*(을|를|은|는|부터)?\s*(좀\s*)?(털어|훔쳐|맡아|챙겨|가져|해)(라|줘|봐|요)?(?=$|[\s.!~,])");
        static readonly Regex SideLootRe = new Regex(@"털|훔|장물|맡|챙|상자|금고");
        static readonly string[] AckSideRight = { "ㅇㅋ 내가 오른쪽", "오케이 오른쪽 내가 털게", "ㅇㅋ 오른쪽 맡을게" };
        static readonly string[] AckSideLeft = { "ㅇㅋ 내가 왼쪽", "오케이 왼쪽 내가 털게", "ㅇㅋ 왼쪽 맡을게" };
        bool ruleAckLong;   // 긴 말이어도 정해 둔 대답을 바로 한다 (나눠 털기는 문장이 길다)
        // 털라는 지시를 받았다 → 대답하느라 멈춰 서서 쳐다보지 않고 바로 움직인다 ("ㅇㅋ" 하면서 간다).
        //   이미 그 구역 안이면 지시(35점)가 바로 끝나서, 예전엔 '동료와 대화'(33점)가 4~10초 더 세워 뒀다 (에디터 시험: "ㅇㅋ" 뒤 6초 서 있다가 출발)
        bool goNow;
        void EndTalk()
        {
            var c = bot != null ? bot.Context : null;
            if (c == null) return;
            c.TalkUntil = -999f;
            c.Rethink = true;
        }

        /// <summary>장물을 왼쪽·오른쪽으로 나눠 털자는 말인가 (테스트용으로 공개): +1 = 듣는 봇이 오른쪽, -1 = 왼쪽, 0 = 아님</summary>
        public static int ParseSide(string text)
        {
            if (string.IsNullOrEmpty(text) || !SideLootRe.IsMatch(text)) return 0;
            var you = SideYouRe.Match(text);
            if (you.Success) return SideSignOf(you.Groups[3].Value);
            var me = SideMeRe.Match(text);
            if (me.Success) return -SideSignOf(me.Groups[3].Value);   // "나는 왼쪽 할게" → 너는 오른쪽
            var cmd = SideCmdRe.Match(text);
            return cmd.Success ? SideSignOf(cmd.Groups[1].Value) : 0;
        }
        static int SideSignOf(string w) { return w.StartsWith("오른") || w.StartsWith("우") ? 1 : -1; }

        /// <summary>나눠 털 구역: 말에 나온 거점 → 말한 사람에게 가까운 거점(45m 안) → 내가 털러 가던 구역</summary>
        ZoneDefinition SideZoneFor(string text, IEnumerable<ZoneDefinition> zones, int speakerSlot)
        {
            if (zones == null) return null;
            foreach (var z in zones) if (z != null && z.kind == ZoneKind.Stronghold && !string.IsNullOrEmpty(z.displayName) && text.Contains(z.displayName)) return z;
            ZoneDefinition best = null; float bd = 45f; Vector3 at = SlotPos(speakerSlot);
            foreach (var z in zones)
            {
                if (z == null || z.kind != ZoneKind.Stronghold) continue;
                float d = BotContext.Flat(at, z.anchor);
                if (d < bd) { bd = d; best = z; }
            }
            if (best != null) return best;
            var ctx = bot != null ? bot.Context : null;
            if (ctx != null && !string.IsNullOrEmpty(ctx.FocusZone) && ctx.Now < ctx.FocusUntil)
                foreach (var z in zones) if (z != null && z.zoneId == ctx.FocusZone && z.kind == ZoneKind.Stronghold) return z;
            return null;
        }

        /// <summary>그 구역에서 내가 맡은 쪽을 적어 둔다 (행동 AI 의 장물 고르기 Tactics.BestSpot 이 읽는다)</summary>
        void GiveSide(int side, ZoneDefinition zone)
        {
            var ctx = bot != null ? bot.Context : null;
            if (ctx == null || zone == null || side == 0) return;
            Vector3 inward = zone.anchor - zone.teleportPoint; inward.y = 0f;   // 문 앞(경찰 순간이동 도착 지점)에서 건물 안쪽으로
            if (inward.sqrMagnitude < 1f) inward = Vector3.forward;
            inward = Mathf.Abs(inward.x) >= Mathf.Abs(inward.z) ? new Vector3(Mathf.Sign(inward.x), 0f, 0f) : new Vector3(0f, 0f, Mathf.Sign(inward.z));   // 건물이 축에 맞춰 서 있다 → 가까운 축으로
            ctx.SideCenter = zone.anchor; ctx.SideRadius = zone.radius; ctx.SideZoneName = zone.displayName;
            ctx.SideRight = new Vector3(inward.z, 0f, -inward.x);   // 들어가는 방향의 오른쪽
            ctx.SideSign = side;
            ctx.SideUntil = Mathf.Max(ctx.FocusUntil, ctx.Now + 150f);
            if (ctx.LootSpotPos.HasValue && ctx.SideOf(ctx.LootSpotPos.Value) < 0) ctx.AbortCurrent = true;   // 지금 털던 자리가 동료 쪽이면 손을 떼고 내 쪽으로
            ctx.Rethink = true;
        }

        /// <summary>받아쓴 말 → 지시 종류 (테스트용으로 공개). cancel = "그만·각자 해". 지시가 아니면 None</summary>
        public static OrderKind ParseOrder(string text, IEnumerable<ZoneDefinition> zones, out ZoneDefinition zone, out bool cancel)
        {
            zone = null; cancel = false;
            if (string.IsNullOrEmpty(text)) return OrderKind.None;
            if (CancelRe.IsMatch(text)) { cancel = true; return OrderKind.None; }
            if (DodgeRe.IsMatch(text)) return OrderKind.Dodge;   // 11/27 "차 온다 비켜"
            if (WaitRe.IsMatch(text)) return OrderKind.Wait;
            if (zones != null)   // 11/27 "은행 지켜"
                foreach (var z in zones)
                    if (z != null && !string.IsNullOrEmpty(z.displayName) && Regex.IsMatch(text, Regex.Escape(z.displayName) + GuardTail)) { zone = z; return OrderKind.Guard; }
            if (WatchRe.IsMatch(text)) return OrderKind.Watch;
            if (HideRe.IsMatch(text)) return OrderKind.Hide;
            if (CopComingRe.IsMatch(text)) return OrderKind.None;   // 경찰이 온다는 알림
            if (DepositRe.IsMatch(text)) return OrderKind.Deposit;   // 11/27
            if (BuyRe.IsMatch(text) && ParseItem(text) != ItemId.None) return OrderKind.Buy;   // 11/27
            ZoneDefinition errandZone;
            if (ParseErrand(text, zones, out errandZone)) { zone = errandZone; return errandZone != null ? OrderKind.Steal : OrderKind.None; }
            if (ChaseRe.IsMatch(text)) return OrderKind.Chase;   // 11/27 (경찰만 따른다)
            if (zones != null)
                foreach (var z in zones)
                    if (z != null && !string.IsNullOrEmpty(z.displayName) && Regex.IsMatch(text, NotCop + Regex.Escape(z.displayName) + ComeRe))
                    { zone = z; return Regex.IsMatch(text, @"털러|훔치러") ? OrderKind.Steal : OrderKind.GoZone; }   // "은행 털러 가자" = 가서 턴다
            if (FollowRe.IsMatch(text)) return OrderKind.Follow;
            if (ComeHereRe.IsMatch(text)) return OrderKind.ComeHere;
            return OrderKind.None;
        }

        string ruleHeard;   // 말 규칙으로 지시를 준 마지막 말 (같은 말에 LLM 판단을 겹치지 않게)
        string[] ruleAck;   // 그 지시에 대해, LLM 이 응답을 못 할 때 대신 할 짧은 대답 (없으면 비상 대사)

        static readonly string[] AckGo = { "ㅇㅋ 갈게", "어 그쪽으로 감", "알았어 간다", "ㅇㅋ 출발" };
        static readonly string[] AckCome = { "어 갈게", "ㅇㅋ 가는 중", "잠깐만 금방 감", "어 지금 감" };
        static readonly string[] AckFollow = { "ㅇㅋ 따라감", "어 붙을게", "ㅇㅋ 뒤에 있을게" };
        static readonly string[] AckWait = { "어 기다릴게", "ㅇㅋ 여기 있음", "어 멈출게", "ㅇㅋ 대기" };
        static readonly string[] AckCancel = { "ㅇㅋ", "알았어", "ㅇㅋ 하던 거 함" };
        static readonly string[] AckWatch = { "ㅇㅋ 망 볼게", "어 내가 볼게", "ㅇㅋ 보고 있을게" };
        static readonly string[] AckHide = { "ㅇㅋ 숨는다", "어 튄다", "알았어 피할게" };
        static readonly string[] AckRescue = { "버텨 금방 감", "어 구하러 감", "기다려 갈게" };
        static readonly string[] AckScatter = { "ㅇㅋ 흩어짐", "어 난 이쪽", "ㅇㅋ 따로 감" };
        // 11/27
        static readonly string[] AckDodge = { "오 땡큐", "어 비킴", "아 깜짝이야", "ㅇㅋ 비킴", "헐 고마워" };
        static readonly string[] AckSteal = { "ㅇㅋ 털러 감", "어 거기 간다", "알았어 털고 옴" };
        static readonly string[] AckGuard = { "ㅇㅋ 지킬게", "어 내가 볼게", "알았어 거기 있을게" };
        static readonly string[] AckDeposit = { "ㅇㅋ 넣으러 감", "어 지금 넣으러 가", "알았어 아지트 감" };
        static readonly string[] AckNoLoot = { "나 장물 없는데", "없어 아직", "나 빈손이야" };
        static readonly string[] AckNoMoney = { "돈 없어", "아 돈 모자라", "나 돈 없음" };
        static readonly string[] AckBagFull = { "가방 꽉 찼어", "칸이 없어", "더 못 들어" };
        // 11/29: 사 오라는 부탁 — 돈이 없으면 "너가 사" 또는 "털고 살게", 돈이 있어도 털던 중이면 "이것만 털고 살게"
        static readonly string[] AckNoMoneyYouBuy = { "돈 없어 너가 사", "나 돈 없어 니가 사", "돈 없음 너 돈 있잖아" };
        static readonly string[] AckNoMoneySave = { "돈 없어 장물 털고 사야 돼", "돈 모자라 하나 털고 살게", "아 돈 없어 털어서 살게" };
        static readonly string[] AckBuyLater = { "이것만 털고 살게", "다른 거 먼저 털고 아지트 갈 때 살게", "장물 털고 아지트 가서 살게" };
        static readonly string[] AckBuyAfterDeposit = { "ㅇㅋ 장물 넣고 살게", "이거 넣고 사 올게", "아지트 가는 김에 살게" };
        static readonly string[] BoughtTails = { " 샀어", " 샀음", " 사 왔어" };
        static readonly string[] AckChase = { "ㅇㅋ 쫓는다", "어 내가 잡을게", "따라간다" };
        static readonly string[] AckWho = { "누구? 안 보이는데", "어디? 못 봤어", "누구 말하는 거야" };
        static readonly string[] AckNoInmate = { "지금 갇힌 사람 없는데", "유치장 비어 있어", "거기 아무도 없어" };
        static readonly string[] Closers = { "아 아냐", "아니 됐어", "아 별거 아냐" };
        // 대답이 "바쁨·나중에" 류면 대화를 안 이어 간다 / "싫어·네가 가" 류면 받은 지시를 취소한다 (LLM 이 engage·order 를 빠뜨려도)
        static readonly Regex BrushOffRe = new Regex(@"나중에|이따(가)?\s*(말|얘기|해|봐)|(지금|나)\s*(좀\s*)?바(빠|쁘|쁨)|바쁘거든|말\s*(좀\s*)?걸지\s*마|귀찮|신경\s*꺼|혼자\s*해|됐고|잠깐만\s*(나중|이따)");
        static readonly Regex RefuseRe = new Regex(@"싫어|싫은데|안\s*(가|갈래|할래|해)(?=$|[\s.!~,])|네가\s*(가|해|직접|좀)|직접\s*(가|해)|알아서\s*해|나중에|바빠");

        static readonly Regex WhereAskRe = new Regex(@"어디(야|냐|니|에\s*있|쯤|임|여)");
        static readonly Regex DoingAskRe = new Regex(@"뭐\s*(해|하냐|하니|하는\s*중|함)|뭐\s*하고\s*있");

        /// <summary>Gemini 가 안 될 때: "어디야?"·"뭐해?"는 게임 상태로 대답할 수 있다 (비상 대사 "잘 안 들렸어" 대신)</summary>
        string LocalAnswer(string heard)
        {
            if (string.IsNullOrEmpty(heard)) return null;
            if (WhereAskRe.IsMatch(heard)) { string w = WhereAmI(); if (w.Length > 0) return "나 " + w; }
            if (DoingAskRe.IsMatch(heard)) { string d = Doing(bot != null ? bot.Context : null); if (d.Length > 0) return d; }
            return null;
        }

        /// <summary>말로 거절했다 → 이 사람이 시킨 지시를 이 봇만 내려놓는다 (기다려는 그대로)</summary>
        void DropOrderFrom(int fromSlot, string said)
        {
            var c = bot != null ? bot.Context : null;
            var o = c != null ? c.Order : null;
            if (o == null || !o.Active(c.Now) || o.fromSlot != fromSlot || o.kind == OrderKind.Wait) return;
            Debug.Log($"[BotVoice] [{Persona}] 말로 거절(\"{said}\") → 받은 지시({o.kind}) 취소, 하던 일로");
            GiveOrder(OrderKind.None, null, fromSlot);
        }
        static readonly string[] ErrandYes = { "아 알았어 갔다 올게", "ㅇㅋ 내가 감", "하 알았어 간다" };
        static readonly string[] ErrandNo = { "네가 직접 가", "아 싫어 네가 가", "나 지금 바빠 네가 좀 가" };
        static readonly string[] ErrandExcuses = { "귀찮아서", "지금 하던 일이 있어서", "거긴 내키지 않아서", "왜 나만 시키냐 싶어서" };
        [Tooltip("\"어디 가서 뭐 가져와\" 같은 부탁을 들어줄 기본 확률. 사람도 매번 들어주진 않는다 (성격·상황으로 가감)")]
        [Range(0f, 1f)] public float errandAcceptChance = 0.7f;

        /// <summary>부탁(심부름)을 들어줄지. 못 움직이면 못 가고, 장물을 들고 있으면 덜 가고, 성격(욕심·조심)으로 가감한다</summary>
        bool WillRunErrand(out string reason)
        {
            reason = "";
            var s = body.State;
            string cant = CantMoveReason(s);
            if (cant.Length > 0) { reason = "지금 " + cant + " 못 움직임"; return false; }
            if (!s.ActsAsThief) { reason = "훔치는 건 내 일이 아님"; return false; }
            float p = errandAcceptChance;
            if (s.carried != null && s.carried.Count > 0) { p -= 0.35f; reason = "지금 장물을 들고 있어서 먼저 내러 가야 함"; }
            var bias = MiniJson.O(SpeechData.Card(llm != null ? llm.personaId : ""), "behavior_bias");
            p += ((float)MiniJson.N(bias, "greedBias", 1) - 1f) * 0.25f - ((float)MiniJson.N(bias, "caution", 1) - 1f) * 0.25f;
            if (UnityEngine.Random.value < Mathf.Clamp(p, 0.1f, 0.95f)) { reason = ""; return true; }
            if (reason.Length == 0) reason = ErrandExcuses[UnityEngine.Random.Range(0, ErrandExcuses.Length)];
            return false;
        }

        /// <summary>이 봇에게 지시를 준다 (None = 지시 풀기). 말 규칙(FollowCommand)과 LLM 판단(ApplyLlmOrder)이 같이 쓴다</summary>
        void GiveOrder(OrderKind kind, ZoneDefinition zone, int fromSlot, int rescueSlot = -1)
        {
            var ctx = bot != null ? bot.Context : null;
            if (ctx == null) return;
            if (kind == OrderKind.None) { ctx.Order = null; ctx.SideSign = 0; ctx.Rethink = true; l3 = "지시 풀림 → 하던 일로"; return; }
            if (kind == OrderKind.Dodge) { GiveDodge(SlotPos(fromSlot)); return; }   // 11/27 하던 지시는 그대로 두고 잠깐 비킨다
            if (kind == OrderKind.Steal) ctx.SideSign = 0;   // 12/1: 새로 털라는 말 → 아까 나눈 쪽은 지운다 (나눠 털자는 말이면 GiveSide 가 바로 다시 적는다)
            if (kind == OrderKind.Deposit || kind == OrderKind.Buy || kind == OrderKind.Chase) return;   // InstantOrder 가 한다
            if (kind == OrderKind.Hide)
            {
                // 숨으라는 말: 아는 경찰이 있으면 그 반대쪽으로 바로 뛰고(도주 50), 그다음 아지트로 간다
                if (zone == null) zone = HideoutZone();
                var cop = Tactics.NearestRemembered(ctx, o => Tactics.IsPoliceLooking(o) && o.condition == PlayerCondition.Normal, 20f, 60f);
                if (cop != null) { ctx.ThreatPosition = cop.info.position; ctx.FleeUntil = ctx.Now + 5f; }
            }
            float dur = kind == OrderKind.Wait ? 15f : kind == OrderKind.Follow ? 45f : kind == OrderKind.Watch ? 40f : kind == OrderKind.Rescue ? 90f : kind == OrderKind.Hide ? 25f : 60f;
            if (zone != null && body != null)   // 먼 구역이면 오래 걸린다 (달리기 약 5m/s, 도주로 끊길 수 있음) → 60~180초
                dur = Mathf.Clamp(30f + Vector3.Distance(body.transform.position, zone.anchor) / 2.5f, 60f, 180f);
            if (kind == OrderKind.Guard) dur += OrderActions.GuardLingerSec;
            ctx.Order = new BotOrder
            {
                kind = kind, fromSlot = fromSlot, rescueSlot = rescueSlot,
                zoneId = zone != null ? zone.zoneId : null, zoneName = zone != null ? zone.displayName : null,
                issuedAt = ctx.Now, until = ctx.Now + dur,
            };
            if (zone != null && (kind == OrderKind.GoZone || kind == OrderKind.Steal || kind == OrderKind.Guard)) ctx.PreferredZone = zone.zoneId;   // 지시가 끝나도 한동안 그 근처에서 일한다
            if (zone != null && kind == OrderKind.Steal) { ctx.FocusZone = zone.zoneId; ctx.FocusUntil = ctx.Now + dur + 120f; }   // 11/27 가는 길에 끊겨도 그 구역 장물을 노린다
            // 11/27 v2: 새로 시킨 일이 아까 하지 말라던 것과 겹치면 새 말이 이긴다 ("은행 가지 마" 뒤에 "은행 가서 털어")
            if (zone != null) ctx.AvoidZones.Remove(zone.zoneId);
            if (kind == OrderKind.Steal) ctx.Bans.Remove("steal");
            if (kind == OrderKind.Rescue) { ctx.Bans.Remove("rescue"); ctx.Bans.Remove("jail"); }
            ctx.Rethink = true;   // 11/26: 판단 주기(0.3초)를 기다리지 않고 이번 프레임에 바로 움직이기 시작
            l3 = "지시 → " + ctx.Order.Doing();
        }

        /// <summary>
        /// 말 규칙이 못 알아들은 지시를 LLM 이 알아들었을 때 (예: "나 있는 데로 튀어와", 받아쓰기가 꼬인 말).
        /// 서버가 대답과 함께 order 를 준다: none / come / follow / wait / cancel / zone:구역이름. 대답(say)과 행동이 어긋나지 않게 한다.
        /// </summary>
        void ApplyLlmOrder(string order, int fromSlot, string heard)
        {
            if (string.IsNullOrEmpty(order)) return;
            order = order.Trim();
            var m = MatchManager.Instance;
            PlayerState speaker = m != null && m.State != null ? m.State.Find(fromSlot) : null;
            if (speaker == null || !SameSide(speaker)) return;
            OrderKind kind = OrderKind.None; ZoneDefinition zone = null; bool cancel = false;
            string o = order.ToLowerInvariant();
            if (o == "come") kind = OrderKind.ComeHere;
            else if (o == "follow") kind = OrderKind.Follow;
            else if (o == "wait") kind = OrderKind.Wait;
            else if (o == "watch") kind = OrderKind.Watch;
            else if (o == "hide" && body.State.ActsAsThief) kind = OrderKind.Hide;
            else if (o == "rescue" && body.State.ActsAsThief) { int rs = RescueTarget(speaker, fromSlot, heard); kind = rs >= 0 ? OrderKind.Rescue : OrderKind.ComeHere; if (rs >= 0) { GiveOrder(kind, null, fromSlot, rs); LastOrder = $"\"{heard}\" → 구출 · {Persona} (LLM 판단)"; LastOrderAt = Time.realtimeSinceStartup; return; } }
            else if (o == "cancel") cancel = true;
            // 11/27: 차 비켜 · 장물 넣어 · 사 와 · 저 도둑 잡아 — 지시를 바꾸지 않고 바로
            else if (o == "dodge") { GiveDodge(SlotPos(fromSlot)); LastOrder = $"\"{heard}\" → 차 피하기 · {Persona} (LLM 판단)"; LastOrderAt = Time.realtimeSinceStartup; return; }
            else if (o == "deposit" && body.State.ActsAsThief) { InstantOrder(OrderKind.Deposit, heard, new List<BotVoice> { this }, speaker, fromSlot); return; }
            else if (o.StartsWith("buy:") && body.State.ActsAsThief) { if (ParseItem(order.Substring(4)) != ItemId.None) InstantOrder(OrderKind.Buy, order.Substring(4), new List<BotVoice> { this }, speaker, fromSlot); return; }
            else if (o == "chase" && body.State.UsesPoliceKit) { InstantOrder(OrderKind.Chase, heard, new List<BotVoice> { this }, speaker, fromSlot); return; }
            // 11/27 v2: 하지 말라는 말 (규칙이 놓친 말) — stop:무엇 / avoid:구역 / resume
            else if (o.StartsWith("stop:") || o.StartsWith("avoid:"))
            {
                string w = order.Substring(order.IndexOf(':') + 1).Trim();
                ZoneDefinition az = null;
                if (m.zones != null) foreach (var z in m.zones) if (z != null && !string.IsNullOrEmpty(z.displayName) && w.Contains(z.displayName)) { az = z; break; }
                string key = o.StartsWith("avoid:") ? (az != null ? "zone" : null) : (BanKeyFromWords(w) ?? (az != null ? "zone" : "current"));
                if (key != null) BanCall(key, az, heard, new List<BotVoice> { this }, fromSlot);
                return;
            }
            else if (o == "resume") { Unban(heard, new List<BotVoice> { this }); return; }
            else if ((o.StartsWith("zone:") || o.StartsWith("steal:") || o.StartsWith("guard:")) && m.zones != null)
            {
                string name = order.Substring(order.IndexOf(':') + 1).Trim();
                foreach (var z in m.zones)
                    if (z != null && !string.IsNullOrEmpty(z.displayName) && name.Length > 0 && (name.Contains(z.displayName) || z.displayName.Contains(name))) { zone = z; break; }
                if (zone != null) kind = o.StartsWith("steal:") && body.State.ActsAsThief ? OrderKind.Steal : o.StartsWith("guard:") ? OrderKind.Guard : OrderKind.GoZone;
            }
            if (!cancel && kind == OrderKind.None) return;
            GiveOrder(cancel ? OrderKind.None : kind, zone, fromSlot);
            string ko = cancel ? "그만" : KindKo(kind, zone);
            Debug.Log($"[BotVoice] 지시(LLM 판단) \"{heard}\" → {order} ({Persona})");
            LastOrder = $"\"{heard}\" → {ko} · {Persona} (LLM 판단)";
            LastOrderAt = Time.realtimeSinceStartup;
        }

        static string CantMoveReason(PlayerState s)
        {
            switch (s.condition)
            {
                case PlayerCondition.Jailed: return "유치장에 갇혀 있어서";
                case PlayerCondition.Cuffed: return "수갑을 차고 있어서";
                case PlayerCondition.Downed: return "쓰러져 있어서";
                case PlayerCondition.Stunned: return "기절해서";
            }
            return "";
        }

        /// <summary>
        /// 같은 편 사람의 말 → 지시 (구역으로 와 / 이리 와·도와줘 / 따라와 / 기다려 / 그만·각자 해).
        /// 받는 봇: "다들·모두"면 그 말을 들은 같은 편 봇 전부 + 이름이 불린 봇 전부 + 대답할 봇. "그만"은 이 사람이 시킨 봇 전부.
        /// 그냥 말하기(마이크 상시)는 주변 잡담도 들어오므로, 이름을 부르거나 쳐다보고 한 말·"다들"이 들어간 말만 지시로 친다. 무전(V)은 일부러 한 말이라 그대로.
        /// 돌려주는 문장은 대답할 봇의 LLM 상황에 붙는다 → 말과 행동이 맞게 ("응 갈게" / "나 지금 갇혀서 못 가").
        /// </summary>
        string FollowCommand(string text, PlayerState speaker, int speakerSlot, bool near, string why)
        {
            var m = MatchManager.Instance;
            goNow = false;
            if (m == null || speaker == null || string.IsNullOrEmpty(text) || !SameSide(speaker)) return "";   // 상대 편(으로 보이는) 사람 말은 따르지 않는다

            ruleAck = null; ruleAckLong = false;
            if (ScatterRe.IsMatch(text)) return Scatter(text, speaker, speakerSlot, near, why);
            // 11/27 v3: 장물 자리 다툼 — 기다리는데 안 비켜 준다 / 털고 있는데 "비켜봐 내가 할게"
            string contest = ContestRefused(text, speakerSlot);
            if (contest != null) return contest;
            if (near && YieldRe.IsMatch(text)) { string y = YieldCall(text, speakerSlot); if (y != null) return y; }
            // 11/27 v2: 하지 말라는 말 → 금지 (말한 대로 바로 그만둔다). 뒤에 이어진 말("중급 말고 하급 털어"의 "하급 털어")만 지시로 본다
            ZoneDefinition avoidZone; string banRest;
            string banKey = ParseBan(text, m.zones, out avoidZone, out banRest);
            bool unban = banKey == null && UnbanRe.IsMatch(text) && SideHasBans(speaker);
            string otext = banKey != null ? banRest : text;
            ZoneDefinition zone; bool cancel;
            OrderKind kind = ParseOrder(otext, m.zones, out zone, out cancel);
            // "구해 줘·꺼내 줘·수갑 풀어 줘" — 말한 사람(또는 이름이 나온 동료)이 수갑·유치장이면 구출 지시. 아니면 예전처럼 "이리 와"
            int rescueSlot = -1;
            if (!cancel && body.State.ActsAsThief && (kind == OrderKind.ComeHere || kind == OrderKind.None) && (RescueRe.IsMatch(otext) || (kind == OrderKind.ComeHere && Caught(speaker))))
            {
                rescueSlot = RescueTarget(speaker, speakerSlot, otext);
                if (rescueSlot >= 0) kind = OrderKind.Rescue;
            }
            if ((kind == OrderKind.Hide) && !body.State.ActsAsThief) kind = OrderKind.None;   // 경찰한테 숨으라는 말은 지시로 안 본다
            // 11/27: 유치장 열어 달라는데 갇힌 우리 편이 없다 → 안 가고 바로 그렇다고 한다
            if (!cancel && body.State.ActsAsThief && kind != OrderKind.Rescue && RescueRe.IsMatch(otext) && otext.Contains("유치장") && RescueTarget(speaker, speakerSlot, otext) < 0)
            { ruleHeard = text; ruleAck = AckNoInmate; return " 방금 동료가 유치장 문 열어 달라고 했는데 지금 유치장에 갇힌 우리 편이 없음 (갈 필요 없음)."; }
            // 11/27: 편에 안 맞는 말은 지시로 안 본다 (경찰한테 훔치라는 말, 도둑한테 도둑 잡으라는 말)
            if ((kind == OrderKind.Steal || kind == OrderKind.Deposit || kind == OrderKind.Buy) && !body.State.ActsAsThief) kind = OrderKind.None;
            if (kind == OrderKind.Chase && !body.State.UsesPoliceKit) kind = OrderKind.None;
            if (kind == OrderKind.Dodge) return DodgeCall(text, speaker, speakerSlot, near);   // 차 조심은 누구한테 한 말인지 따지지 않는다 (길 위에 있는 봇이 비킨다)
            ZoneDefinition errandZone = null;
            bool errand = false;
            if (!cancel) errand = ParseErrand(otext, m.zones, out errandZone);
            if (errand && errandZone == null)   // 어디서인지 안 말한 부탁 → 움직임은 그대로, 대답만 성격대로
                return " 방금 동료가 장물을 훔쳐 오라고 부탁했다 (어디서인지는 말 안 함). 들어줄지는 네 상황과 성격대로 정해라 — 귀찮으면 \"네가 직접 가\" 식으로 받아쳐도 된다.";
            // 11/29: 개구멍 설치 ("입구는 은행 출구는 아지트", "여기랑 아지트 개구멍 뚫어") — "사 와"보다 먼저 본다 (사서 놓는 것까지 한다)
            if (!cancel && banKey == null && body.State.ActsAsThief && TunnelRe.IsMatch(otext)) { kind = OrderKind.Tunnel; errand = false; }
            // 12/1: 장물 나눠 털기 ("은행 가서 너가 오른쪽 장물 털고 내가 왼쪽 털게") → 그 구역 털러 가되 내 쪽만
            int side = !cancel && banKey == null && !unban && kind != OrderKind.Tunnel && body.State.ActsAsThief ? ParseSide(otext) : 0;
            if (side != 0)
            {
                ZoneDefinition sz = zone != null ? (zone.kind == ZoneKind.Stronghold ? zone : null) : SideZoneFor(otext, m.zones, speakerSlot);
                if (sz != null) { zone = sz; kind = OrderKind.Steal; errand = false; }
                else side = 0;
            }
            if (!cancel && kind == OrderKind.None && banKey == null && !unban) return "";

            bool everyone = false;
            foreach (var w in EveryoneWords) if (text.Contains(w)) { everyone = true; break; }
            why = why ?? "";
            Partner cp;
            bool calledMe = why.Contains("이어감") && called.TryGetValue(speakerSlot, out cp) && cp.bot == this && Time.realtimeSinceStartup < cp.until;   // 12/1: 방금 나를 불러 놓고 이어서 한 말
            if (near && !everyone && !why.Contains("이름 불림") && !why.Contains("바라봄") && !why.Contains("혼자") && !calledMe)   // 혼자 = 옆에 봇이 하나뿐이라 그 봇한테 한 말
            {
                Debug.Log($"[BotVoice] 지시처럼 들렸지만 무시: 그냥 말하기인데 누구한테 한 말인지 불분명 (\"{text}\", {why})");
                return "";
            }

            var obey = new List<BotVoice>();
            foreach (var b in All)
            {
                if (!b.Active || !b.SameSide(speaker) || obey.Contains(b)) continue;
                bool named = !string.IsNullOrEmpty(b.Persona) && text.Contains(b.Persona);
                bool hears = near ? b.HearsNearFrom(speakerSlot) : b.OnRadioWith(speaker);   // 무전 지시는 같은 채널(무전기 있음)만 들린다
                var c = b.bot != null ? b.bot.Context : null;
                bool mine = cancel && c != null && c.Order != null && c.Order.fromSlot == speakerSlot;   // "그만"은 이 사람이 시킨 봇 모두에게
                if ((everyone && hears) || (named && hears) || mine) obey.Add(b);
            }
            if (!obey.Contains(this)) obey.Add(this);
            if (unban) return Unban(text, obey);
            string banNote = banKey != null ? BanCall(banKey, avoidZone, text, obey, speakerSlot) : "";
            if (banKey != null && (cancel || kind == OrderKind.None)) return banNote;   // 하지 말라는 말만 있었다
            if (kind == OrderKind.Tunnel) return TunnelCall(text, speaker, speakerSlot);   // 11/29 (한 명만 한다: 이름 불린 봇·대답하는 봇)

            if (errand)
            {
                // 심부름: 봇마다 들어줄지 정한다 → 가는 봇만 지시를 받는다. 대답(LLM)에는 정한 대로 알려서 말과 행동이 맞게 한다
                var doers = new List<BotVoice>();
                string myReason = "";
                foreach (var b in obey) { string r; if (b.WillRunErrand(out r)) doers.Add(b); else if (b == this) myReason = r; }
                foreach (var b in doers) b.GiveOrder(OrderKind.Steal, zone, speakerSlot);   // 11/27: 가서 그 구역 장물부터 턴다
                ruleHeard = text;
                bool iGo = doers.Contains(this);
                ruleAck = iGo ? ErrandYes : ErrandNo;
                Debug.Log($"[BotVoice] 부탁 \"{text}\" → {zone.displayName}에서 가져오기 · 들어줌: {(doers.Count > 0 ? string.Join(", ", doers.ConvertAll(b => b.Persona)) : "없음")}{(iGo ? "" : $" · {Persona} 거절({myReason})")}");
                LastOrder = $"\"{text}\" → {zone.displayName}에서 가져오기 · " + (doers.Count > 0 ? string.Join(", ", doers.ConvertAll(b => b.Persona)) : Persona + " 거절");
                LastOrderAt = Time.realtimeSinceStartup;
                if (iGo) return $" 방금 동료가 {zone.displayName}에 가서 장물을 훔쳐 오라고 부탁했고, 들어주기로 해서 그쪽으로 가는 중. (간다고 짧게 말해라. 생색을 내거나 투덜대도 된다.)";
                return $" 방금 동료가 {zone.displayName}에 가서 장물을 훔쳐 오라고 부탁했지만 안 들어주기로 했다 — {myReason}. (간다고 하지 마라. 투덜대며 거절하거나 \"네가 직접 가\" 식으로 받아쳐라.)";
            }
            if (!cancel && (kind == OrderKind.Deposit || kind == OrderKind.Buy || kind == OrderKind.Chase)) return InstantOrder(kind, text, obey, speaker, speakerSlot);   // 11/27
            foreach (var b in obey) b.GiveOrder(cancel ? OrderKind.None : kind, zone, speakerSlot, rescueSlot);
            if (!cancel && kind == OrderKind.Steal) goNow = true;
            bool split = side != 0 && !cancel && kind == OrderKind.Steal;
            if (split) GiveSide(side, zone);   // 나눠 털기는 대답하는 봇 하나만 (말한 사람과 둘이 나눈 것)
            ruleHeard = text;   // 이 말은 규칙으로 처리했다 → LLM 판단으로 다시 주지 않는다
            string what = cancel ? "그만" : kind == OrderKind.GoZone ? zone.zoneId : kind.ToString();
            Debug.Log($"[BotVoice] 지시 \"{text}\" → {what} (따르는 봇: {string.Join(", ", obey.ConvertAll(b => b.Persona))})");
            string kindKo = cancel ? "그만" : KindKo(kind, zone);
            LastOrder = $"\"{text}\" → {kindKo} · {string.Join(", ", obey.ConvertAll(b => b.Persona))}";
            LastOrderAt = Time.realtimeSinceStartup;

            // 대답할 봇의 LLM 에 줄 문장 — 지금 실제로 할 수 있는지까지 맞게
            string all = everyone ? "다 같이 " : "";
            ruleAck = cancel ? AckCancel : kind == OrderKind.GoZone ? AckGo : kind == OrderKind.ComeHere ? AckCome : kind == OrderKind.Follow ? AckFollow
                    : kind == OrderKind.Watch ? AckWatch : kind == OrderKind.Hide ? AckHide : kind == OrderKind.Rescue ? AckRescue
                    : kind == OrderKind.Steal ? AckSteal : kind == OrderKind.Guard ? AckGuard : AckWait;
            if (split) { ruleAck = side > 0 ? AckSideRight : AckSideLeft; ruleAckLong = true; }
            if (cancel) return " 방금 동료가 각자 하던 거 하라고 해서 원래 하던 일로 돌아감.";
            string order = kind == OrderKind.GoZone ? $"{all}{zone.displayName}(으)로 오라고"
                         : split ? $"{zone.displayName} 장물을 나눠 털자고 (나는 {(side > 0 ? "오른쪽" : "왼쪽")}, 동료는 {(side > 0 ? "왼쪽" : "오른쪽")} — 입구로 들어가면서 본 방향)"
                         : kind == OrderKind.Steal ? $"{all}{zone.displayName} 가서 장물 털라고"
                         : kind == OrderKind.Guard ? $"{all}{zone.displayName} 지키라고"
                         : kind == OrderKind.Follow ? $"{all}따라오라고"
                         : kind == OrderKind.ComeHere ? $"{all}오라고 불러서"
                         : kind == OrderKind.Watch ? $"{all}망 봐 달라고"
                         : kind == OrderKind.Hide ? $"{all}숨으라고"
                         : kind == OrderKind.Rescue ? (rescueSlot == speakerSlot ? "자기 좀 구해 달라고" : $"{NameOfSlot(rescueSlot)} 좀 구해 달라고")
                         : $"{all}기다리라고";
            string cant = CantMoveReason(body.State);
            if (cant.Length > 0 && kind != OrderKind.Wait) { ruleAck = null; return $" 방금 동료가 {order} 했지만 지금 {cant} 못 감 (풀리면 감)."; }
            if (kind == OrderKind.GoZone && zone.Contains(body.transform.position)) return $" 방금 동료가 {order} 했는데 이미 {zone.displayName} 안이라 여기서 기다리는 중.";
            if (kind == OrderKind.Steal && zone.Contains(body.transform.position)) return $" 방금 동료가 {order} 했는데 이미 {zone.displayName} 안이라 바로 터는 중.";
            switch (kind)
            {
                case OrderKind.GoZone: return $" 방금 동료가 {order} 해서 그쪽으로 가는 중.";
                case OrderKind.Steal: return $" 방금 동료가 {order} 해서 {zone.displayName} 털러 가는 중.";
                case OrderKind.Guard: return $" 방금 동료가 {order} 해서 {zone.displayName} 지키러 가는 중.";
                case OrderKind.Follow: return $" 방금 동료가 {order} 해서 동료 따라가는 중.";
                case OrderKind.ComeHere: return $" 방금 동료가 {order} 동료한테 가는 중.";
                case OrderKind.Wait: return $" 방금 동료가 {order} 해서 그 자리에서 기다리는 중.";
                case OrderKind.Watch: return $" 방금 동료가 {order} 해서 그 옆에서 경찰 오는지 둘러보는 중.";
                case OrderKind.Hide: return $" 방금 동료가 {order} 해서 경찰 피해 숨으러 가는 중.";
                case OrderKind.Rescue: return $" 방금 동료가 {order} 해서 풀어 주러 가는 중" + (Jailed(rescueSlot) ? " (유치장 문 열러)." : " (수갑 풀러).");
            }
            return "";
        }

        // ═════════════ 장물 자리 다툼 (11/27 v3) ═════════════
        // 사람끼리 하는 그대로: 가던 자리를 동료가 먼저 털고 있으면 "아 너가 하고 있었네"(딴 데로) 또는 "비켜봐 그거 내가 할게"(옆에서 잠깐 기다림 →
        // 비켜 주면 "땡큐" 하고 털고, 안 비켜 주면 "에이 알았어 딴 데 간다"). 내가 털고 있는데 사람이 바짝 붙으면 "아 비켜봐 내가 하고 있잖아".
        // 사람이 "비켜봐 내가 할게" 하면 양보하고 비켜 준다. 말과 행동이 같다 (기다린다고 했으면 기다리고, 간다고 했으면 간다).
        static readonly string[] YieldLines = { "아 너가 하고 있었네", "아 먼저 하고 있었구나", "ㅇㅋ 딴 데 갈게", "아 선수 쳤네" };
        static readonly string[] AskLines = { "비켜봐 그거 내가 할게", "야 그거 내가 하려 했는데", "아 비켜봐 내가 딸게", "그거 내가 찜했는데" };
        static readonly string[] GiveUpLines = { "에이 알았어 딴 데 간다", "치사해 ㅋㅋ 딴 데 감", "알았어 너 해" };
        static readonly string[] ThanksTakeLines = { "땡큐", "오 고마워", "ㅋㅋ 고마워" };
        static readonly string[] BusyLines = { "아 비켜봐 내가 하고 있잖아", "여기 내가 하는 중", "딴 데 가 딴 데", "아 왜 붙어 ㅋㅋ 내가 하고 있어" };
        static readonly string[] YieldAck = { "아 알았어 너 해", "ㅇㅋ 양보함", "치사하네 ㅋㅋ 해" };
        static readonly Regex YieldRe = new Regex(@"내가\s*(할게|딸게|털게|할래|할\s*거|먼저|찜)|내\s*거(야|임|라고)|비켜\s*(봐|줘|라|요)?(?=$|[\s.!~,])|양보\s*(해|좀)");
        static readonly HashSet<string> LootActs = new HashSet<string> { "중급 장물", "하급 장물", "상급 장물", "카드키 삽입", "떨어진 장물 줍기" };
        float lastContestAt = -999f, lastBanterAt = -999f;
        bool contestAsked; int contestSlot = -1;
        readonly Dictionary<int, float> closeSince = new Dictionary<int, float>(), crowdedAt = new Dictionary<int, float>();

        float AskChance()
        {
            var bias = MiniJson.O(SpeechData.Card(llm != null ? llm.personaId : ""), "behavior_bias");
            return Mathf.Clamp(0.45f + ((float)MiniJson.N(bias, "greedBias", 1) - 1f) * 0.3f, 0.2f, 0.8f);
        }

        bool HumanAllyWithin(float dist)
        {
            var m = MatchManager.Instance;
            if (m == null || m.State == null) return false;
            foreach (var p in m.State.players) if (p != null && p.slot != Slot && !p.isBot && SameSide(p) && Within(p.slot, dist)) return true;
            return false;
        }

        // ═════════════ 11/29 개구멍 설치 지시 ═════════════
        // "개구멍 입구는 은행 앞에, 출구는 아지트에 놔" / "은행이랑 아지트 개구멍으로 이어" / "여기에 개구멍 뚫어" (출구를 안 말하면 아지트)
        // 개구멍이 없으면 상점에서 사서 한다. 살 돈이 없으면 "개구멍 살 돈 없어" / 부탁한 사람이 돈이 있으면 반쯤 "너가 사 와"
        static readonly Regex TunnelRe = new Regex(@"개구멍.*(설치|놔|놓|깔|뚫|만들|연결|이어|박아|입구|출구)|(입구|출구).*개구멍");
        static readonly Regex HereRe = new Regex(@"여기|요기|이쪽|이\s+쪽|내\s*(앞|옆|쪽|자리|위치)|나\s*있는\s*(데|곳)");
        static readonly string[] AckTunnelBuy = { "ㅇㅋ 개구멍 사서 뚫을게", "상점 들렀다 가서 놓을게", "알았어 사서 놓는다" };
        static readonly string[] AckTunnelNoMoney = { "개구멍 살 돈 없어", "돈 없어서 개구멍 못 사", "개구멍 비싸 돈 없어" };
        static readonly string[] AckTunnelYouBuy = { "개구멍 없어 너가 사 와", "돈 없어 개구멍 너가 사", "나 개구멍 없음 니가 사" };
        static readonly string[] AckTunnelBag = { "가방 꽉 차서 개구멍 못 사", "칸이 없어 개구멍 못 들어" };
        static readonly string[] TunnelMidLines = { "입구 놨어 출구 놓으러 감", "입구 됐고 이제 출구 간다" };
        static readonly string[] TunnelFailLines = { "개구멍 못 뚫었어", "아 거기 설치가 안 돼", "개구멍 실패했어 미안" };

        /// <summary>개구멍 한쪽 끝: 구역이거나 "여기"(말한 사람 자리)</summary>
        public struct TunnelEnd
        {
            public ZoneDefinition zone; public bool here; public int at;
            public bool Valid { get { return zone != null || here; } }
            public bool Same(TunnelEnd o) { return Valid && o.Valid && (here ? o.here : zone == o.zone); }
        }

        /// <summary>
        /// 말에서 입구·출구 자리를 찾는다 (테스트용으로 공개). 장소 = 구역 이름 또는 "여기/이쪽/내 앞".
        /// "입구는 은행" 처럼 입구·출구 뒤에 은/는/을/를/이/가가 오면 뒤의 장소, "은행에 입구" 처럼 아니면 앞의 장소. 입구·출구 말이 없으면 처음 나온 곳이 입구, 다음이 출구
        /// </summary>
        public static void ParseTunnel(string text, IEnumerable<ZoneDefinition> zones, out TunnelEnd entrance, out TunnelEnd exit)
        {
            entrance = default(TunnelEnd); exit = default(TunnelEnd);
            if (string.IsNullOrEmpty(text)) return;
            var spots = new List<TunnelEnd>();
            if (zones != null)
                foreach (var z in zones)
                {
                    if (z == null || string.IsNullOrEmpty(z.displayName)) continue;
                    int i = text.IndexOf(z.displayName, StringComparison.Ordinal);
                    if (i >= 0) spots.Add(new TunnelEnd { zone = z, at = i });
                }
            foreach (System.Text.RegularExpressions.Match m in HereRe.Matches(text)) spots.Add(new TunnelEnd { here = true, at = m.Index });
            if (spots.Count == 0) return;
            spots.Sort((a, b) => a.at.CompareTo(b.at));
            int ki = text.IndexOf("입구", StringComparison.Ordinal), ko = text.IndexOf("출구", StringComparison.Ordinal);
            if (ki < 0 && ko < 0) { entrance = spots[0]; if (spots.Count > 1) exit = spots[1]; return; }
            int a1 = ki >= 0 ? NearSpot(text, spots, ki, ko, -1) : -1;
            int b1 = ko >= 0 ? NearSpot(text, spots, ko, ki, a1) : -1;
            if (a1 >= 0) entrance = spots[a1];
            if (b1 >= 0) exit = spots[b1];
            // 하나만 짚어 말했으면 남은 장소가 다른 쪽
            if (spots.Count > 1 && (a1 < 0) != (b1 < 0))
            {
                int used = a1 >= 0 ? a1 : b1, rest = used == 0 ? 1 : 0;
                if (a1 < 0) entrance = spots[rest]; else exit = spots[rest];
            }
        }

        static int NearSpot(string text, List<TunnelEnd> spots, int k, int other, int skip)
        {
            bool topic = k + 2 < text.Length && "는은을를이가".IndexOf(text[k + 2]) >= 0;
            int before = -1, after = -1;
            for (int j = 0; j < spots.Count; j++)
            {
                if (j == skip) continue;
                int p = spots[j].at;
                bool crosses = other >= 0 && ((p < other && other < k) || (k < other && other < p));   // 다른 쪽(입구/출구) 말을 건너가면 그쪽 장소
                if (p < k && !crosses) before = j;
                else if (p > k && after < 0 && !crosses) after = j;
            }
            if (topic) return after >= 0 ? after : before;
            return before >= 0 ? before : after;
        }

        static string TunnelName(TunnelEnd e) { return e.here ? "여기" : e.zone != null ? e.zone.displayName : "?"; }
        Vector3 TunnelPos(TunnelEnd e, int speakerSlot)
        {
            if (e.here) { var p = SlotBody(speakerSlot); return p != null ? p.transform.position : body.transform.position; }
            return e.zone != null ? e.zone.anchor : body.transform.position;
        }

        string TunnelCall(string text, PlayerState speaker, int speakerSlot)
        {
            var c = bot != null ? bot.Context : null;
            var m = MatchManager.Instance;
            ruleHeard = text; ruleAck = null;
            if (c == null || m == null) return "";
            TunnelEnd a, b;
            ParseTunnel(text, m.zones, out a, out b);
            var hide = HideoutZone();
            // 빠진 쪽 채우기: 아무 데도 안 말함 → 여기 ↔ 아지트 / 하나만 → 나머지는 아지트 (그게 아지트면 여기)
            if (!a.Valid && !b.Valid) { a = new TunnelEnd { here = true }; b = new TunnelEnd { zone = hide }; }
            else if (!b.Valid) { if (a.zone != null && a.zone == hide) { b = a; a = new TunnelEnd { here = true }; } else b = new TunnelEnd { zone = hide }; }
            else if (!a.Valid) a = b.here || (b.zone != null && b.zone != hide) ? new TunnelEnd { zone = hide } : new TunnelEnd { here = true };
            if (a.Same(b)) b = a.zone == hide ? new TunnelEnd { here = true } : new TunnelEnd { zone = hide };
            if (!a.Valid || !b.Valid) return "";
            string inN = TunnelName(a), outN = TunnelName(b);
            string cant = CantMoveReason(body.State);
            if (cant.Length > 0) return $" 방금 동료가 개구멍 입구는 {inN}, 출구는 {outN}에 놓으라고 했지만 지금 {cant} 못 감.";
            bool has = Tactics.SlotOf<CatchTheThief.Game.Items.HoleTunnel>(c) >= 0;
            var row = c.View.Rules.items.Lookup(ItemId.HoleTunnel);
            int price = row != null ? row.price : 60;
            if (!has && c.View.EmptySlot() < 0) { ruleAck = AckTunnelBag; return " 방금 동료가 개구멍 놓으라고 했는데 개구멍이 없고 가방이 꽉 차서 못 삼. (못 한다고 짧게 말해라.)"; }
            if (!has && body.State.money < price)
            {
                bool youBuy = speaker != null && speaker.money >= price && UnityEngine.Random.value < 0.5f;
                ruleAck = youBuy ? AckTunnelYouBuy : AckTunnelNoMoney;
                Debug.Log($"[BotVoice] [{Persona}] 개구멍 지시 \"{text}\" → 못 함 (개구멍 없음, 돈 {body.State.money}/{price}{(youBuy ? ", 너가 사" : "")})");
                return $" 방금 동료가 개구멍 놓으라고 했는데 개구멍이 없고 살 돈도 모자람(가진 돈 {body.State.money}, 값 {price}). "
                     + (youBuy ? "(그 동료는 돈이 있으니 돈 없다고, 직접 사라고 받아쳐라.)" : "(돈 없어서 못 한다고 짧게 말해라.)");
            }
            Vector3 pin = TunnelPos(a, speakerSlot), pout = TunnelPos(b, speakerSlot);
            Vector3 first = has || c.World.Shop == null ? pin : c.World.Shop.position;
            float dist = Vector3.Distance(body.transform.position, first) + (has ? 0f : Vector3.Distance(first, pin)) + Vector3.Distance(pin, pout);
            c.Order = new BotOrder
            {
                kind = OrderKind.Tunnel, fromSlot = speakerSlot, issuedAt = c.Now, until = c.Now + Mathf.Clamp(30f + dist / 2.5f, 90f, 240f),
                tunnelIn = pin, tunnelOut = pout, inName = inN, outName = outN,
            };
            c.Bans.Remove("shop");
            c.Rethink = true;
            l3 = "지시 → " + c.Order.Doing();
            ruleAck = has ? new[] { $"ㅇㅋ 입구 {inN} 출구 {outN}", "알았어 개구멍 뚫으러 감", $"ㅇㅋ {inN}{(Batchim(inN) ? "이랑" : "랑")} {outN} 이을게" } : AckTunnelBuy;
            LastOrder = $"\"{text}\" → 개구멍 (입구 {inN}, 출구 {outN}{(has ? "" : ", 사서")}) · {Persona}";
            LastOrderAt = Time.realtimeSinceStartup;
            Debug.Log($"[BotVoice] [{Persona}] 개구멍 지시 \"{text}\" → 입구 {inN} {pin}, 출구 {outN} {pout}{(has ? "" : " (먼저 상점에서 삼)")}");
            return $" 방금 동료가 개구멍을 입구는 {inN}, 출구는 {outN}에 놓으라고 해서 " + (has ? "" : "상점에서 개구멍 사서 ") + "하러 가는 중. (알았다고 짧게 말해라.)";
        }

        /// <summary>개구멍 진행 보고: 입구를 놓고 출구가 멀면 "입구 놨어", 다 되면 "개구멍 연결했어", 못 하면 "못 뚫었어" (14m 안이면 육성, 멀면 같은 채널 무전)</summary>
        void TunnelReport(BotContext ctx)
        {
            var o = ctx != null ? ctx.Order : null;
            if (o == null || o.kind != OrderKind.Tunnel || o.reported || body == null) return;
            string line = null; bool final = false;
            if (o.failed) { line = Pick(TunnelFailLines); final = true; }
            else if (o.tunnelStage >= 2) { line = $"개구멍 연결했어 {o.inName}{(Batchim(o.inName) ? "이랑" : "랑")} {o.outName}"; final = true; }
            else if (o.tunnelStage == 1 && !o.midReported && Vector3.Distance(o.tunnelIn, o.tunnelOut) > 25f) line = Pick(TunnelMidLines);
            if (line == null) return;
            if (busy) { if (ctx.Now - o.issuedAt > 300f) o.reported = true; return; }
            if (final) o.reported = true; else o.midReported = true;
            var from = SlotState(o.fromSlot);
            if (from == null || from.isBot || body.State.condition != PlayerCondition.Normal) return;
            bool near = Within(o.fromSlot, 14f);
            if (!near && !OnRadioWith(from)) return;
            Debug.Log($"[BotVoice] [{Persona}] 개구멍 보고 → \"{line}\" ({(near ? "육성" : "무전")})");
            Say(line, near);
        }

        // ── 11/29: 부탁받은 물건을 샀으면 부탁한 사람에게 "후추 스프레이 샀어" (14m 안이면 육성, 멀면 같은 채널 무전) ──
        // 돈 모아서 / 털고 나서 사기로 한 건 꼭 말하고, 바로 산 건 반쯤만 (BuyRequest 가 정한다)
        void PurchaseReport(BotContext ctx)
        {
            if (ctx == null || ctx.WantBought == ItemId.None || body == null) return;
            if (ctx.Now - ctx.WantBoughtAt < 1.2f) return;   // 산 게 반영될 때까지
            var item = ctx.WantBought;
            var row = ctx.View.Rules.items.Lookup(item);
            bool bought = item == ItemId.Radio ? body.State.radioBought : row != null && body.State.money <= ctx.WantBoughtMoney - row.price;
            if (!bought) { if (ctx.Now - ctx.WantBoughtAt > 4f) ctx.WantBought = ItemId.None; return; }
            if (!ctx.WantBoughtReport) { ctx.WantBought = ItemId.None; return; }
            if (busy) { if (ctx.Now - ctx.WantBoughtAt > 12f) ctx.WantBought = ItemId.None; return; }
            ctx.WantBought = ItemId.None;
            var from = SlotState(ctx.WantBoughtFrom);
            if (from == null || from.isBot || body.State.condition != PlayerCondition.Normal) return;
            bool near = Within(ctx.WantBoughtFrom, 14f);
            if (!near && !OnRadioWith(from)) return;
            string line = ItemName(item) + Pick(BoughtTails);
            Debug.Log($"[BotVoice] [{Persona}] 부탁받은 {ItemName(item)} 삼 → {NameOfSlot(ctx.WantBoughtFrom)}에게 \"{line}\" ({(near ? "육성" : "무전")})");
            Say(line, near);
        }

        void LootBanter(BotContext ctx)
        {
            if (ctx == null || body == null || !body.State.ActsAsThief) return;
            float t = Time.realtimeSinceStartup;
            // ① 가던 자리를 동료가 먼저 털고 있다
            if (ctx.ContestSlot >= 0 && ctx.ContestAt > lastContestAt + 0.01f && ctx.Now - ctx.ContestAt < 1.5f && body.State.condition == PlayerCondition.Normal)
            {
                lastContestAt = ctx.ContestAt;
                var other = SlotState(ctx.ContestSlot);
                bool human = other != null && !other.isBot;
                bool someoneHears = human ? Within(ctx.ContestSlot, 16f) : HumanAllyWithin(16f);   // 봇끼리면 옆에 사람이 있을 때만 (들을 사람이 없으면 말할 필요 없다)
                if (other != null && someoneHears && !busy && t - lastBanterAt > 15f)
                {
                    lastBanterAt = t;
                    bool ask = human && UnityEngine.Random.value < AskChance();
                    if (ask) { ctx.ContestUntil = ctx.Now + 7f; contestSlot = ctx.ContestSlot; contestAsked = true; ctx.Rethink = true; }
                    string line = Pick(ask ? AskLines : YieldLines);
                    Debug.Log($"[BotVoice] [{Persona}] 자리 다툼 → {NameOfSlot(ctx.ContestSlot)}: \"{line}\" ({(ask ? "옆에서 기다림 7초" : "딴 데로")})");
                    Say(line, true);
                    Glance(ctx.ContestSlot, 2f);
                }
            }
            // ② "비켜봐" 해 놓고 기다린 끝: 비켜 줬으면 "땡큐", 안 비켜 줬으면 "에이 알았어" 하고 딴 데로 (그 자리는 40초 양보)
            if (contestAsked && ctx.Now >= ctx.ContestUntil)
            {
                contestAsked = false;
                bool still = Tactics.AllyWorkingAt(ctx, ctx.ContestPos).HasValue;
                if (still) { ctx.YieldPos = ctx.ContestPos; ctx.YieldUntil = ctx.Now + 40f; }
                if (!busy && body.State.condition == PlayerCondition.Normal) Say(Pick(still ? GiveUpLines : ThanksTakeLines), true);
            }
            // ③ 내가 털고 있는데 사람 동료가 바짝 붙었다 (0.6초 넘게)
            var m = MatchManager.Instance;
            if (m == null || m.State == null) return;
            bool working = body.IsHolding && LootActs.Contains(TopActivity(ctx.Activity));
            foreach (var p in m.State.players)
            {
                if (p == null || p.slot == Slot || p.isBot || !SameSide(p) || p.condition != PlayerCondition.Normal) continue;
                bool close = working && Within(p.slot, 1.8f);
                if (!close) { closeSince.Remove(p.slot); continue; }
                float since;
                if (!closeSince.TryGetValue(p.slot, out since)) { closeSince[p.slot] = t; continue; }
                float last;
                if (t - since < 0.6f || busy || (crowdedAt.TryGetValue(p.slot, out last) && t - last < 25f)) continue;
                crowdedAt[p.slot] = t;
                string line = Pick(BusyLines);
                Debug.Log($"[BotVoice] [{Persona}] 털고 있는데 {NameOfSlot(p.slot)} 붙음 → \"{line}\"");
                Say(line, true);
                break;
            }
        }

        // ── 11/28: 같은 편이 나한테 무기·도구를 씀 → "아니 뭐해 왜 나한테 휘둘러" ──
        // 규칙상 같은 편은 안 맞는다(효과 없음). 그래도 사람이라면 한마디 한다. 쳐다보고, 자꾸 그러면 점점 세게 말한다.
        // 사람이 한 것만 (봇끼리는 안 함). 잠입 경찰 봇이 도둑한테 맞을 뻔해도 도둑인 척 똑같이 반응한다.
        static bool ffSubscribed;
        readonly Dictionary<int, int> ffCount = new Dictionary<int, int>();       // 사람 슬롯 → 최근 연달아 쓴 횟수
        readonly Dictionary<int, float> ffLastAt = new Dictionary<int, float>();
        readonly Dictionary<int, int> ffSpoken = new Dictionary<int, int>();      // 그 사람한테 이번에 몇 번 말했나 (말할수록 세게)
        float ffSpokeAt = -99f;
        const float FfResetSec = 12f, FfLineGapSec = 2.5f;

        static readonly string[] FfMelee1 = { "아니 뭐해 왜 나한테 휘둘러", "그걸 왜 나한테 쓰냐", "야야 나야 나 왜 때려", "어어 나 같은 편이야", "그걸 왜 나한테 휘두르냐", "아 깜짝이야 왜 나한테 그래" };
        static readonly string[] FfMelee2 = { "야 그만해 진짜", "아 왜 자꾸 나한테 휘둘러", "또? 왜 또 나야", "장난치지 말고 저쪽 가서 해" };
        static readonly string[] FfMelee3Thief = { "아 진짜 왜 이래 ㅋㅋ 그만 좀 해", "너 혹시 잠입 경찰이냐? ㅋㅋ", "나 말고 경찰을 때리라고 경찰을" };
        static readonly string[] FfMelee3Police = { "아 진짜 왜 이래 ㅋㅋ 그만 좀 해", "나 말고 도둑을 잡으라고 도둑을", "한 번만 더 하면 진짜 화낸다" };
        static readonly string[] FfCrowbar = { "빠루를 왜 나한테 휘둘러", "빠루로 같은 편 때리면 어떡해" };
        static readonly string[] FfHammer = { "망치는 좀 아니지 왜 나한테 휘둘러", "아 망치로 나 치지 마" };
        static readonly string[] FfPlank = { "각목을 왜 나한테 휘둘러", "각목 내려놔 ㅋㅋ 나야 나" };
        static readonly string[] FfBaton = { "경관봉을 왜 나한테 휘둘러", "야 나 경찰이야 왜 쳐" };
        static readonly string[] FfTaser1 = { "테이저를 왜 나한테 쏴", "어어 나 경찰이야 쏘지 마", "그거 도둑한테 쏘라고" };
        static readonly string[] FfTaser2 = { "야 또 쏘냐 그만해", "테이저 나한테 그만 쏴 진짜" };
        static readonly string[] FfCuff1 = { "수갑을 왜 나한테 채워 ㅋㅋ", "나 말고 도둑한테 채워", "야 나 경찰이야 수갑 치워" };
        static readonly string[] FfCuff2 = { "아 그만 좀 해 ㅋㅋ 나 말고 도둑", "수갑 또? 진짜 왜 그래" };
        static readonly string[] FfPepper1 = { "아 뭐야 나한테 뿌리지 마", "그걸 왜 나한테 뿌려", "후추는 경찰한테 뿌려야지", "어 매워 매워 ㅋㅋ 왜 나한테 뿌려" };
        static readonly string[] FfPepper2 = { "아 또 뿌리냐 그만해", "야 나한테 그만 뿌려 진짜" };

        static void OnFriendlyFire(PlayerState user, PlayerState target, ItemId item)
        {
            if (user == null || target == null || user.isBot) return;   // 사람이 한 것만
            foreach (var b in All)
                if (b.Active && b.Slot == target.slot) { b.ReactFriendlyFire(user, item); return; }
        }

        void ReactFriendlyFire(PlayerState user, ItemId item)
        {
            var s = body != null ? body.State : null;
            if (s == null || s.condition != PlayerCondition.Normal) return;
            float t = Time.realtimeSinceStartup;
            int n;
            float last;
            int spoken;
            if (!ffCount.TryGetValue(user.slot, out n) || !ffLastAt.TryGetValue(user.slot, out last) || t - last > FfResetSec) { n = 0; ffSpoken[user.slot] = 0; }
            n++;
            ffCount[user.slot] = n;
            ffLastAt[user.slot] = t;
            ffSpoken.TryGetValue(user.slot, out spoken);
            Glance(user.slot, n >= 2 ? 3f : 2f);   // 일단 그쪽을 본다 (걸음은 안 멈춤 — 도망 중일 수 있다)
            // 좌클릭을 누르고 있으면 0.6초마다 휘두른다 → 휘두른 횟수가 아니라 "내가 몇 번째 말하나"로 세게 말한다. 세 번 말한 뒤로는 6초에 한 번만
            float gap = spoken >= 3 ? 6f : FfLineGapSec;
            if (busy || t - ffSpokeAt < gap) return;   // 말하는 중이거나 방금 말했으면 쳐다보기만
            string line = FriendlyFireLine(item, spoken + 1);
            if (line == null) return;
            ffSpokeAt = t;
            ffSpoken[user.slot] = spoken + 1;
            Debug.Log($"[BotVoice] [{Persona}] 같은 편 {NameOfSlot(user.slot)} 이(가) 나한테 {Labels.Of(item)} 씀 ({n}번째, 반응 {spoken + 1}번째) → \"{line}\"");
            Say(line, true);
        }

        string FriendlyFireLine(ItemId item, int n)
        {
            bool police = body.State.UsesPoliceKit;
            switch (item)
            {
                case ItemId.Taser: return Pick(n >= 2 ? FfTaser2 : FfTaser1);
                case ItemId.Handcuffs: return Pick(n >= 2 ? FfCuff2 : FfCuff1);
                case ItemId.PepperSpray: return Pick(n >= 2 ? FfPepper2 : FfPepper1);
            }
            if (n >= 3) return Pick(police ? FfMelee3Police : FfMelee3Thief);
            if (n == 2) return Pick(FfMelee2);
            string[] tool = item == ItemId.Crowbar ? FfCrowbar : item == ItemId.Hammer ? FfHammer : item == ItemId.Plank ? FfPlank : item == ItemId.Baton ? FfBaton : null;
            return tool != null && UnityEngine.Random.value < 0.5f ? Pick(tool) : Pick(FfMelee1);
        }

        /// <summary>사람이 "비켜봐 내가 할게"·"내가 딸게"·"내 거야": 옆에서 장물을 털던(털러 가던) 봇이 그 자리를 양보하고 비켜 준다</summary>
        string YieldCall(string text, int speakerSlot)
        {
            var c = bot != null ? bot.Context : null;
            if (c == null) return null;
            bool working = LootActs.Contains(TopActivity(c.Activity));
            if (!working || !Within(speakerSlot, 4.5f)) return null;   // 장물 일 중이 아니면 다른 뜻 ("비켜" = 차 피하기 등)
            Vector3 spot = c.LootSpotPos.HasValue ? c.LootSpotPos.Value : body.transform.position;
            c.YieldPos = spot; c.YieldUntil = c.Now + 40f; c.ContestUntil = -999f; contestAsked = false;
            c.Rethink = true; c.AbortCurrent = true;   // 이번 프레임에 다른 자리를 고른다 → 하던 손 작업을 놓고 그쪽으로 걸어간다 (사람도 그냥 딴 데로 간다. 실내에서 '비키기'로 움직이면 벽을 돌아 멀리 갔다)
            ruleHeard = text; ruleAck = YieldAck;
            LastOrder = $"\"{text}\" → 자리 양보 · {Persona}";
            LastOrderAt = Time.realtimeSinceStartup;
            Debug.Log($"[BotVoice] [{Persona}] \"{text}\" → 털던 자리 양보하고 비킴");
            return " 방금 동료가 내가 털던 장물 자리를 자기가 하겠다고 비켜 달라고 해서 양보하고 비켜 줌. 투덜대도 되지만 양보한다고 말해라.";
        }

        /// <summary>"비켜봐 내가 할게" 하고 기다리는 중에 그 사람이 "싫어·내가 할 거야" → 포기하고 딴 데로</summary>
        string ContestRefused(string text, int speakerSlot)
        {
            var c = bot != null ? bot.Context : null;
            if (c == null || !contestAsked || speakerSlot != contestSlot || c.Now >= c.ContestUntil) return null;
            if (!RefuseRe.IsMatch(text) && !YieldRe.IsMatch(text) && !Regex.IsMatch(text, @"안\s*비켜|저리\s*가|꺼져|딴\s*데\s*가")) return null;
            contestAsked = false; c.ContestUntil = c.Now; c.YieldPos = c.ContestPos; c.YieldUntil = c.Now + 40f; c.Rethink = true;
            ruleHeard = text; ruleAck = GiveUpLines;
            Debug.Log($"[BotVoice] [{Persona}] 자리 안 비켜 줌 (\"{text}\") → 딴 데로");
            return " 방금 동료가 자기가 털던 자리를 안 비켜 준다고 해서 포기하고 딴 데로 감.";
        }

        // ═════════════ 11/27 v2: 하지 말라는 말 → 그 일을 바로 그만두고 한동안 안 한다 (말과 행동을 맞춘다) ═════════════
        string ruleBanKey, ruleBanZone;   // 규칙으로 막은 것 (말로 거절하면 다시 푼다)

        /// <summary>같은 편 봇 중 지금 금지가 걸린 봇이 있나 ("이제 털어도 돼"를 풀기로 볼지)</summary>
        static bool SideHasBans(PlayerState speaker)
        {
            foreach (var b in All)
            {
                var c = b.bot != null ? b.bot.Context : null;
                if (c == null || !b.SameSide(speaker)) continue;
                foreach (var kv in c.Bans) if (c.Now < kv.Value) return true;
                foreach (var kv in c.AvoidZones) if (c.Now < kv.Value) return true;
            }
            return false;
        }

        /// <summary>
        /// 들은 봇들이 그 일을 그만두고(하던 손 작업도 놓는다 — UtilitySelector 가 점수를 0 으로) 90초(절대·계속이면 10분) 안 한다.
        /// 맞지 않게 된 지시·부탁(그 구역으로 가라, 구하러 가라, 쫓아라, 사 와라)도 같이 푼다. 대답할 봇(this)의 LLM 상황 문장을 돌려준다
        /// </summary>
        string BanCall(string key, ZoneDefinition avoid, string text, List<BotVoice> obey, int speakerSlot)
        {
            float dur = AlwaysRe.IsMatch(text ?? "") ? 600f : 90f;
            string myWhat = ""; bool myDoing = false;
            var who = new List<string>();
            if (key == "current")   // "그만해" — 이 사람이 시킨 지시는 받은 봇 모두 푼다 (예전 "그만해"와 같음)
                foreach (var b in All)
                {
                    var c0 = b.bot != null ? b.bot.Context : null;
                    if (c0 != null && c0.Order != null && c0.Order.Active(c0.Now) && c0.Order.fromSlot == speakerSlot && !obey.Contains(b)) b.GiveOrder(OrderKind.None, null, speakerSlot);
                }
            foreach (var b in obey)
            {
                var c = b.bot != null ? b.bot.Context : null;
                if (c == null) continue;
                string k = key;
                string top = TopActivity(c.Activity);
                bool doing = false;
                string what = "";
                if (k == "current")
                {
                    if (c.Order != null && c.Order.Active(c.Now)) { what = "시킨 일(" + c.Order.Doing() + ")"; b.GiveOrder(OrderKind.None, null, speakerSlot); doing = true; k = null; }
                    else
                    {
                        k = BotContext.BanKeyOf(top);
                        if (k == null) { if (b == this) myWhat = ""; continue; }   // 막을 일이 아니다 (돌아다니는 중 등)
                    }
                }
                if (k == "zone" && avoid != null)
                {
                    c.AvoidZones[avoid.zoneId] = c.Now + dur;
                    doing = c.PreferredZone == avoid.zoneId || c.Focused(avoid.zoneId) || (c.Order != null && c.Order.zoneId == avoid.zoneId);
                    if (c.FocusZone == avoid.zoneId) c.FocusUntil = -999f;
                    if (c.PreferredZone == avoid.zoneId) c.PreferredZone = null;
                    if (c.Order != null && c.Order.Active(c.Now) && c.Order.zoneId == avoid.zoneId) b.GiveOrder(OrderKind.None, null, speakerSlot);
                    what = avoid.displayName + " 가기";
                }
                else if (k != null)
                {
                    c.Bans[k] = c.Now + dur;
                    doing = doing || c.IsBanned(top);
                    var o = c.Order;
                    bool stealKey = k == "steal" || k == "mid" || k == "low" || k == "high";
                    if (o != null && o.Active(c.Now) && ((o.kind == OrderKind.Steal && k == "steal") || (o.kind == OrderKind.Rescue && (k == "rescue" || k == "jail")))) { b.GiveOrder(OrderKind.None, null, speakerSlot); doing = true; }
                    if (stealKey && k == "steal") c.FocusUntil = -999f;
                    if (k == "chase") c.HuntSlot = -1;
                    if (k == "shop") c.ClearWant();
                    what = what.Length > 0 ? what : BanText(k);
                }
                c.Rethink = true;   // 이번 프레임에 다시 고른다 → 하던 락픽·홀드를 바로 놓는다
                if (doing) c.AbortCurrent = true;   // 같은 행동(장물 털기)이라도 대상이 바뀌는 경우 (구역 피하기)
                who.Add(b.Persona + (doing ? "(하던 것 멈춤)" : ""));
                if (b == this) { myWhat = what; myDoing = doing; }
            }
            ruleHeard = text; ruleBanKey = key; ruleBanZone = avoid != null ? avoid.zoneId : null;
            ruleAck = BanAck(key, avoid);
            string label = key == "zone" && avoid != null ? avoid.displayName + " 가지 말기" : key == "current" ? "하던 것 그만" : BanText(key) + " 금지";
            LastOrder = $"\"{text}\" → {label} · {(who.Count > 0 ? string.Join(", ", who) : "없음")}";
            LastOrderAt = Time.realtimeSinceStartup;
            Debug.Log($"[BotVoice] 금지 \"{text}\" → {label} {dur:0}초 ({(who.Count > 0 ? string.Join(", ", who) : "해당 봇 없음")})");
            if (myWhat.Length == 0) return " 방금 동료가 하던 거 그만하라고 함 (지금 따로 하던 건 없음).";
            return myDoing ? $" 방금 동료가 {myWhat} 하지 말라고 해서 바로 그만두고 다른 거 하는 중 (한동안 안 함). 알았다고 짧게 말해라 — 계속 한다고 하지 마라."
                           : $" 방금 동료가 {myWhat} 하지 말라고 해서 안 하기로 함. 알았다고 짧게 말해라.";
        }

        /// <summary>"이제 털어도 돼", "다시 해도 돼": 들은 봇들의 금지를 푼다 (말에 나온 종류만, 없으면 전부)</summary>
        string Unban(string text, List<BotVoice> obey)
        {
            string k = BanKeyFromWords(text);
            var who = new List<string>();
            foreach (var b in obey)
            {
                var c = b.bot != null ? b.bot.Context : null;
                if (c == null || (c.Bans.Count == 0 && c.AvoidZones.Count == 0)) continue;
                if (k == null) { c.Bans.Clear(); c.AvoidZones.Clear(); }
                else { c.Bans.Remove(k); if (k == "steal") { c.Bans.Remove("mid"); c.Bans.Remove("low"); c.Bans.Remove("high"); } }
                c.Rethink = true;
                who.Add(b.Persona);
            }
            ruleHeard = text; ruleAck = AckUnban;
            LastOrder = $"\"{text}\" → 다시 해도 됨 · {string.Join(", ", who)}";
            LastOrderAt = Time.realtimeSinceStartup;
            Debug.Log($"[BotVoice] 금지 풀림 \"{text}\" ({string.Join(", ", who)})");
            return " 방금 동료가 아까 하지 말라던 거 이제 다시 해도 된다고 함.";
        }

        /// <summary>말로 거절했다("이것만 따고") → 규칙으로 걸었던 금지를 이 봇만 푼다 (말과 행동을 맞춘다)</summary>
        void LiftBan(string said)
        {
            var c = bot != null ? bot.Context : null;
            if (c == null || ruleBanKey == null) return;
            if (ruleBanKey == "zone") { if (ruleBanZone != null) c.AvoidZones.Remove(ruleBanZone); }
            else { c.Bans.Remove(ruleBanKey); if (ruleBanKey == "current") c.Bans.Clear(); }
            c.Rethink = true;
            Debug.Log($"[BotVoice] [{Persona}] 말로 거절(\"{said}\") → 금지({ruleBanKey}) 풀고 하던 거 계속");
            ruleBanKey = null;
        }

        /// <summary>상황 문장용: 동료가 하지 말라고 해서 안 하는 것</summary>
        static string BansText(BotContext c)
        {
            if (c == null || (c.Bans.Count == 0 && c.AvoidZones.Count == 0)) return "";
            var l = new List<string>();
            foreach (var kv in c.Bans) if (c.Now < kv.Value) l.Add(BanText(kv.Key));
            foreach (var kv in c.AvoidZones) if (c.Now < kv.Value) { var z = c.View.Zone(kv.Key); if (z != null) l.Add(z.displayName + " 가기"); }
            return string.Join(", ", l);
        }

        // ═════════════ 11/27 새 지시: 차 비켜 · 장물 넣어 · 사 와 · 저 도둑 잡아 ═════════════
        void GiveDodge(Vector3 from)
        {
            var c = bot != null ? bot.Context : null;
            if (c == null || CantMoveReason(body.State).Length > 0) return;
            c.DodgePoint = OrderActions.DodgeSpot(c, from);
            c.DodgeUntil = c.Now + 3.5f;
            c.Rethink = true;
        }

        /// <summary>"뒤에 차 온다 비켜": 말이 들린 같은 편 봇 중 차도 위에 있거나 이름이 불린 봇이 보도로 비킨다. 대답할 봇은 옆이면 길이 아니어도 옆으로 비킨다</summary>
        string DodgeCall(string text, PlayerState speaker, int speakerSlot, bool near)
        {
            var told = new List<string>();
            Vector3 from = SlotPos(speakerSlot);
            bool me = false;
            foreach (var b in All)
            {
                if (!b.Active || b.body == null || !b.SameSide(speaker) || CantMoveReason(b.body.State).Length > 0) continue;
                if (!b.HearsNearFrom(speakerSlot) && !(!near && b.OnRadioWith(speaker))) continue;
                bool named = !string.IsNullOrEmpty(b.Persona) && text.Contains(b.Persona);
                bool onRoad = CatchTheThief.Game.World.TrafficSystem.OnCarriageway(b.body.transform.position);
                if (!named && !onRoad && !(b == this && b.HearsNearFrom(speakerSlot))) continue;
                b.GiveDodge(from);
                told.Add(b.Persona);
                if (b == this) me = true;
            }
            ruleHeard = text; ruleAck = AckDodge;
            LastOrder = $"\"{text}\" → 차 피하기 · {(told.Count > 0 ? string.Join(", ", told) : "없음")}";
            LastOrderAt = Time.realtimeSinceStartup;
            Debug.Log($"[BotVoice] 지시 \"{text}\" → 차 피하기 ({(told.Count > 0 ? string.Join(", ", told) : "길 위에 봇 없음")})");
            return me ? " 방금 동료가 차 온다고 비키라고 해서 보도로 비키는 중." : " 방금 동료가 차 조심하라고 함.";
        }

        /// <summary>지시(Order)를 바꾸지 않고 바로 하는 부탁 — 장물 넣어(Deposit) · 사 와(Buy) · 저 도둑 잡아(Chase).
        /// 봇마다 할 수 있는지 보고(장물·돈·가방·대상), 대답할 봇(this)의 바로 할 대답과 LLM 상황 문장을 정한다</summary>
        string InstantOrder(OrderKind kind, string text, List<BotVoice> obey, PlayerState speaker, int speakerSlot)
        {
            string myNote = ""; string[] myAck = null;
            ItemId item = kind == OrderKind.Buy ? ParseItem(text) : ItemId.None;
            int target = kind == OrderKind.Chase ? ChaseTargetFor(speakerSlot, text) : -1;
            var did = new List<string>();
            foreach (var b in obey)
            {
                var c = b.bot != null ? b.bot.Context : null;
                if (c == null) continue;
                string note; string[] ack;
                string cant = CantMoveReason(b.body.State);
                if (kind == OrderKind.Deposit)
                {
                    if (!b.body.State.HasLoot) { note = " 방금 동료가 장물 넣으라고 했는데 나는 장물이 없음."; ack = AckNoLoot; }
                    else if (cant.Length > 0) { note = $" 방금 동료가 장물 넣으라고 했지만 지금 {cant} 못 감."; ack = null; }
                    else
                    {
                        if (c.Order != null && c.Order.kind != OrderKind.Wait) c.Order = null;   // 하던 지시를 접고 아지트로 (장물 제출은 원래 제일 먼저 하는 일)
                        c.Bans.Remove("submit"); if (c.World.SubmitBox != null) c.AvoidZones.Remove(c.World.SubmitBox.zoneId ?? "");
                        c.FocusUntil = -999f; c.Rethink = true;
                        note = " 방금 동료가 장물 아지트에 넣으라고 해서 넣으러 가는 중."; ack = AckDeposit; did.Add(b.Persona);
                    }
                }
                else if (kind == OrderKind.Buy)
                {
                    var row = c.View.Rules.items.Lookup(item);
                    string nm = ItemName(item);
                    var st = b.body.State;
                    if (row == null || row.price <= 0) { note = $" 방금 동료가 {nm} 사 오라고 했는데 상점에 그런 건 없음."; ack = null; }
                    else if (item == ItemId.Radio && st.radioBought) { note = " 방금 동료가 무전기 사라고 했는데 이미 있음."; ack = new[] { "나 무전기 있어", "이미 샀어" }; }
                    else if (item != ItemId.Radio && c.View.EmptySlot() < 0) { note = $" 방금 동료가 {nm} 사 오라고 했는데 가방이 꽉 참."; ack = AckBagFull; }
                    else if (st.money < row.price)
                    {
                        // 11/29: 돈이 모자람 → 부탁한 동료가 돈이 있으면 반쯤 "돈 없어 너가 사", 아니면 "돈 없어 장물 털고 살게" (털어서 돈이 모이면 산다, 4분)
                        bool youBuy = speaker != null && speaker.money >= row.price && UnityEngine.Random.value < 0.5f;
                        if (youBuy)
                        {
                            note = $" 방금 동료가 {nm} 사 오라고 했는데 나는 돈이 모자라고(가진 돈 {st.money}, 값 {row.price}) 그 동료는 돈이 있어서 직접 사라고 하기로 함. (돈 없다고, 네가 사라고 받아쳐라.)";
                            ack = AckNoMoneyYouBuy;
                        }
                        else
                        {
                            c.WantItem = item; c.WantItemUntil = c.Now + 240f; c.WantSince = c.Now; c.WantFrom = speakerSlot; c.WantSaving = true; c.WantDeferred = false; c.Bans.Remove("shop");
                            note = $" 방금 동료가 {nm} 사 오라고 했는데 돈이 모자라서(가진 돈 {st.money}, 값 {row.price}) 장물 털어 돈 모은 다음 사기로 함. (돈 없어서 장물 털고 사야 한다고 짧게 말해라.)";
                            ack = AckNoMoneySave; did.Add(b.Persona);
                        }
                    }
                    else
                    {
                        // 11/29: 돈이 있음 → 장물을 들고 있으면 넣고 나서 / 장물을 털던 중이면 반쯤(상점이 멀면 30%) "이것만 털고 살게" — 아지트 갈 때 산다 / 아니면 바로 사러 간다
                        bool looting = LootActs.Contains(TopActivity(c.Activity));
                        float shopDist = c.World.Shop != null ? Vector3.Distance(b.body.transform.position, c.World.Shop.position) : 0f;
                        bool later = !st.HasLoot && ((looting && UnityEngine.Random.value < 0.5f) || (!looting && shopDist > 60f && UnityEngine.Random.value < 0.3f));
                        c.WantItem = item; c.WantItemUntil = c.Now + (later ? 240f : 90f); c.WantSince = c.Now; c.WantFrom = speakerSlot; c.WantSaving = false; c.WantDeferred = later; c.Bans.Remove("shop");
                        if (!later) c.Rethink = true;
                        if (st.HasLoot) { note = $" 방금 동료가 {nm} 사 오라고 해서 장물 먼저 넣고 상점 들를 거임. (장물 넣고 산다고 짧게 말해라.)"; ack = AckBuyAfterDeposit; }
                        else if (later) { note = $" 방금 동료가 {nm} 사 오라고 했는데 하던 장물 먼저 털고 아지트 갈 때 사기로 함. (지금 바로 가지는 않고, 털고 나서 아지트 가서 산다고 말해라.)"; ack = AckBuyLater; }
                        else { note = $" 방금 동료가 {nm} 사 오라고 해서 상점 들르는 중."; ack = new[] { "ㅇㅋ " + nm + " 사 올게", "어 상점 들를게", "알았어 사 옴" }; }
                        did.Add(b.Persona);
                    }
                }
                else
                {
                    if (target < 0) { note = " 방금 동료가 도둑 잡으라고 했는데 누구 말하는지 모르겠음 (안 보임)."; ack = AckWho; }
                    else if (cant.Length > 0) { note = $" 방금 동료가 도둑 잡으라고 했지만 지금 {cant} 못 감."; ack = null; }
                    else
                    {
                        c.HuntSlot = target; c.HuntUntil = c.Now + 20f; c.Bans.Remove("chase"); c.Bans.Remove("fight"); c.Bans.Remove("taser");
                        var tpc = SlotBody(target);
                        if (tpc != null) c.Memory.Record(c.View.Observe(tpc), c.Now);
                        c.Rethink = true;
                        note = $" 방금 동료가 {ShortPlace(PlaceOfSlot(target))}에 있는 도둑 잡으라고 해서 쫓아가는 중."; ack = AckChase; did.Add(b.Persona);
                    }
                }
                if (b == this) { myNote = note; myAck = ack; }
            }
            ruleHeard = text; ruleAck = myAck;
            string what = kind == OrderKind.Deposit ? "장물 넣기" : kind == OrderKind.Buy ? ItemName(item) + " 사기" : "도둑 잡기" + (target >= 0 ? $"({target + 1}번)" : "(대상 없음)");
            LastOrder = $"\"{text}\" → {what} · " + (did.Count > 0 ? string.Join(", ", did) : "못 함");
            LastOrderAt = Time.realtimeSinceStartup;
            Debug.Log($"[BotVoice] 부탁 \"{text}\" → {what} (하는 봇: {(did.Count > 0 ? string.Join(", ", did) : "없음")})");
            return myNote;
        }

        /// <summary>(경찰) 잡으라는 도둑: "3번" → 3번, 아니면 말한 사람이 보는 쪽(35도·45m 안)의 도둑 차림, 없으면 말한 사람에게 가장 가까운 도둑 차림(25m)</summary>
        int ChaseTargetFor(int speakerSlot, string text)
        {
            var m = MatchManager.Instance;
            var sp = SlotBody(speakerSlot);
            var ctx = bot != null ? bot.Context : null;
            if (m == null || m.State == null || sp == null || ctx == null) return -1;
            var nm = NumberSlotRe.Match(text ?? "");
            if (nm.Success)
            {
                int slot = SlotOfNumber(int.Parse(nm.Groups[1].Value));   // 12/1: 번호는 판마다 무작위 배정이라 슬롯 순서(번호-1)가 아니다 → 머리 위 번호로 찾는다
                var st = slot >= 0 ? SlotState(slot) : null;
                if (st != null && slot != speakerSlot && st.condition != PlayerCondition.Jailed) return slot;
            }
            int best = -1; float bestScore = float.MaxValue;
            Vector3 at = sp.transform.position; Vector3 fwd = sp.transform.forward; fwd.y = 0f;
            foreach (var p in m.State.players)
            {
                if (p == null || p.slot == speakerSlot || p.slot == Slot || p.condition == PlayerCondition.Jailed) continue;
                var pc = m.Controller(p.slot);
                if (pc == null) continue;
                if (ctx.View.Observe(pc).looksPolice) continue;   // 경찰 차림은 뺀다 (잠입 경찰은 도둑 차림이라 구분 못 하는 게 맞다)
                Vector3 d = pc.transform.position - at; d.y = 0f;
                float dist = d.magnitude;
                if (dist > 45f) continue;
                float ang = dist > 0.5f ? Vector3.Angle(fwd, d) : 0f;
                float score = ang <= 35f ? ang + dist * 0.5f : dist <= 25f ? 100f + dist : float.MaxValue;
                if (score < bestScore) { bestScore = score; best = p.slot; }
            }
            return best;
        }

        // ── 11/27 미리 예상할 수 있는 질문은 게임 상태로 바로 (LLM 1~1.5초 없이) ──
        static readonly Regex CopAskRe = new Regex(@"경찰(?!서)\s*(이|은|는|들|들은)?\s*(어디|봤|보여|보이|있어|있냐|있음|있니|없어|없냐|근처|쪽)");
        static readonly Regex MyWhereRe = new Regex(@"^(너|넌|니|너는|지금|너\s*지금)?\s*(어디(야|냐|니|임|여|쯤|에\s*있어|에\s*있냐|있어|있냐|감|가|가는\s*중)|위치\s*(어디|알려|좀))$");
        static readonly Regex LootAskRe = new Regex(@"장물\s*(은|는|좀)?\s*(있어|있냐|있음|있니|몇\s*개|챙겼|들었|들고\s*있|얼마)");
        static readonly Regex OkAskRe = new Regex(@"^(너\s*)?(괜찮아|괜찮냐|괜찮니|살았어|살아\s*있어|무사해|안\s*잡혔어|잡혔어|잡혔냐|어때)$");

        string FastAnswer(string heard)
        {
            if (string.IsNullOrEmpty(heard) || heard.Length > 22 || (heard == ruleHeard && ruleAck != null) || body == null) return null;
            string b = Bare(heard);
            if (b.Length == 0 || b.Length > 16) return null;
            var ctx = bot != null ? bot.Context : null;
            var s = body.State;
            if (s.ActsAsThief && ctx != null && CopAskRe.IsMatch(b))
            {
                var vis = Tactics.NearestVisible(ctx, Tactics.IsPoliceLooking, 60f);
                if (vis.HasValue) { string p = ShortPlace(PlaceOf(vis.Value.position)); return Pick(new[] { "지금 " + p + " 쪽에 있어", "보여 " + p + " 쪽", "어 근처에 있어 조심해" }); }
                var r = Tactics.NearestRemembered(ctx, Tactics.IsPoliceLooking, 90f);
                if (r != null) { string p = ShortPlace(PlaceOf(r.info.position)); return Pick(new[] { "아까 " + p + " 쪽에서 봤어", p + " 쪽에서 봤음", "좀 전에 " + p + " 쪽에 있었어" }); }
                return Pick(new[] { "못 봤어", "안 보이는데", "아직 못 봄" });
            }
            if (MyWhereRe.IsMatch(b)) { string w = WhereAmI(); if (w.Length == 0) return null; string sw = ShortPlace(w); return Pick(new[] { "나 " + sw, sw, "지금 " + sw, sw + "임" }); }
            if (b.Length <= 10 && DoingAskRe.IsMatch(b)) { string d = Doing(ctx); if (d.Length == 0) return null; return Pick(new[] { d, "나 " + d, "어 " + d }); }
            if (s.ActsAsThief && LootAskRe.IsMatch(b))
            {
                int n = s.carried.Count;
                return n == 0 ? Pick(new[] { "아직 없어", "없어 아직", "나 빈손" }) : n == 1 ? Pick(new[] { "하나 들고 있어", "한 개 있음", "어 하나 챙김" }) : Pick(new[] { n + "개 들고 있어", "어 " + n + "개" });
            }
            if (OkAskRe.IsMatch(b))
            {
                switch (s.condition)
                {
                    case PlayerCondition.Cuffed: return Pick(new[] { "아니 수갑 찼어 구해줘", "잡혔어 풀어줘" });
                    case PlayerCondition.Jailed: return Pick(new[] { "유치장이야 꺼내줘", "갇혔어 ㅠ" });
                    case PlayerCondition.Downed: case PlayerCondition.Stunned: return Pick(new[] { "쓰러졌어 잠깐만", "아 맞았어" });
                    default: return Pick(new[] { "어 괜찮아", "멀쩡함", "ㅇㅇ 괜찮아" });
                }
            }
            return null;
        }

        static string KindKo(OrderKind kind, ZoneDefinition zone)
        {
            switch (kind)
            {
                case OrderKind.GoZone: return zone != null ? zone.displayName + "(으)로" : "구역으로";
                case OrderKind.ComeHere: return "이리 와";
                case OrderKind.Follow: return "따라와";
                case OrderKind.Watch: return "망 봐 줘";
                case OrderKind.Hide: return "숨어";
                case OrderKind.Rescue: return "구해 줘";
                case OrderKind.Steal: return zone != null ? zone.displayName + " 털어" : "털어";
                case OrderKind.Guard: return zone != null ? zone.displayName + " 지켜" : "지켜";
                case OrderKind.Dodge: return "차 비켜";
                default: return "기다려";
            }
        }

        static ZoneDefinition HideoutZone()
        {
            var m = MatchManager.Instance;
            if (m == null || m.zones == null) return null;
            foreach (var z in m.zones) if (z != null && z.kind == ZoneKind.Hideout) return z;
            return null;
        }

        static PlayerState SlotState(int slot) { var m = MatchManager.Instance; return m != null && m.State != null ? m.State.Find(slot) : null; }
        static bool Caught(PlayerState s) { return s != null && (s.condition == PlayerCondition.Cuffed || s.condition == PlayerCondition.Jailed); }
        static bool Jailed(int slot) { var s = SlotState(slot); return s != null && s.condition == PlayerCondition.Jailed; }

        /// <summary>슬롯 → 부르는 이름 (봇은 페르소나 이름, 사람은 닉네임, 없으면 "N번")</summary>
        static string NameOfSlot(int slot)
        {
            foreach (var b in All) if (b != null && b.Slot == slot && !string.IsNullOrEmpty(b.Persona)) return b.Persona;
            var s = SlotState(slot);
            if (s != null && !string.IsNullOrEmpty(s.displayName)) return s.displayName;
            return (slot + 1) + "번";
        }

        /// <summary>구해 줄 사람: 말한 사람이 잡혀 있으면 그 사람, 아니면 말에 이름이 나온 잡힌 동료, 아니면 가장 가까운 잡힌 동료 (없으면 -1)</summary>
        int RescueTarget(PlayerState speaker, int speakerSlot, string text)
        {
            if (Caught(speaker)) return speakerSlot;
            var m = MatchManager.Instance;
            if (m == null || m.State == null) return -1;
            int best = -1; float bestD = float.MaxValue;
            foreach (var p in m.State.players)
            {
                if (p == null || p.slot == Slot || !SameSide(p) || !Caught(p)) continue;
                string n = NameOfSlot(p.slot);
                if (!string.IsNullOrEmpty(text) && n.Length > 0 && text.Contains(n)) return p.slot;
                var pc = m.Controller(p.slot);
                float d = pc != null && body != null ? Vector3.Distance(pc.transform.position, body.transform.position) : 999f;
                if (d < bestD) { bestD = d; best = p.slot; }
            }
            return best;
        }

        /// <summary>"흩어져": 들은 같은 편 봇들이 각자 다른 거점으로 간다 (몰려다니면 한 번에 잡힌다)</summary>
        string Scatter(string text, PlayerState speaker, int speakerSlot, bool near, string why)
        {
            var m = MatchManager.Instance;
            var spots = new List<ZoneDefinition>();
            if (m != null && m.zones != null) foreach (var z in m.zones) if (z != null && z.kind == ZoneKind.Stronghold) spots.Add(z);
            var group = new List<BotVoice>();
            foreach (var b in All)
                if (b.Active && b.SameSide(speaker) && (near ? b.HearsNearFrom(speakerSlot) : b.OnRadioWith(speaker)) && CantMoveReason(b.body.State).Length == 0) group.Add(b);
            if (!group.Contains(this)) group.Add(this);
            int start = UnityEngine.Random.Range(0, Mathf.Max(1, spots.Count));
            var told = new List<string>();
            for (int i = 0; i < group.Count; i++)
            {
                var b = group[i];
                if (spots.Count == 0) { b.GiveOrder(OrderKind.None, null, speakerSlot); continue; }
                // 지금 있는 거점은 건너뛴다 (이미 거기면 흩어진 게 아니다)
                ZoneDefinition z = spots[(start + i) % spots.Count];
                if (spots.Count > 1 && z.Contains(b.body.transform.position)) z = spots[(start + i + 1) % spots.Count];
                b.GiveOrder(OrderKind.GoZone, z, speakerSlot);
                told.Add(b.Persona + "→" + z.displayName);
            }
            ruleHeard = text;
            ruleAck = AckScatter;
            Debug.Log($"[BotVoice] 지시 \"{text}\" → 흩어지기 ({string.Join(", ", told)})");
            LastOrder = $"\"{text}\" → 흩어지기 · {string.Join(", ", told)}";
            LastOrderAt = Time.realtimeSinceStartup;
            var mine = bot != null && bot.Context != null ? bot.Context.Order : null;
            return mine != null && mine.kind == OrderKind.GoZone ? $" 방금 동료가 흩어지자고 해서 혼자 {mine.zoneName} 쪽으로 가는 중." : " 방금 동료가 흩어지자고 함.";
        }

        /// <summary>사람 말이 먼저다: 먼저 말하기를 생각하는 중이면 접고, 이미 말하는 중이면 끝날 때까지(최대 10초) 기다렸다가 대답</summary>
        IEnumerator RespondWhenFree(int speakerSlot, string heard, string note, long asrMs, string why, bool near)
        {
            if (busy && proactiveThinking) cancelProactive = true;
            float w0 = Time.realtimeSinceStartup;
            while (busy)
            {
                if (Time.realtimeSinceStartup - w0 > 10f)
                {
                    Skip($"{Persona} 하던 말이 안 끝나서 대답 못 함");
                    yield break;
                }
                yield return null;
            }
            yield return Respond(speakerSlot, heard, note, asrMs, why, near);
        }

        IEnumerator Respond(int speakerSlot, string heard, string note, long asrMs, string why, bool near)
        {
            busy = true;
            var info = new ReplyInfo { persona = Persona, role = RoleLabel, why = why, asrMs = asrMs, action = "" , say = "" };
            try
            {
                var sw = Stopwatch.StartNew();
                SpeechResult said = null; string err = null;
                string situation = Situation(heard) + note;
                bool pre = false; long preAt = -1;   // 생각하는 동안 "음..." 으로 먼저 입을 열었나
                string quick = QuickReply(heard) ?? (SameSide(SlotState(speakerSlot)) ? FastAnswer(heard) : null);   // 상대 편한테 위치·경찰 본 곳을 바로 알려 주지 않는다   // 11/27: "어디야?"·"경찰 봤어?"·"장물 있어?"는 게임 상태로 바로
                if (quick != null)
                {
                    // 11/25 v3: "다들 들려?"·"너 이름 뭐야?"는 답이 정해져 있다 → LLM(1~2초) 없이 바로 (시연에서 제일 많이 하는 말)
                    said = new SpeechResult { action = "radio", say = quick, tone = "평범", quickChatId = -1,
                                              reason = "바로 대답", model = "rule", mode = "tobe", newFacts = new MemoryFact[0], order = "none" };
                }
                else if (QuickAck(heard))
                {
                    // 11/25 v2: 짧은 지시("멈춰", "따라와", "은행으로 와")는 행동은 바로 하는데 말은 LLM(1~6초)을 기다려서 늦었다
                    //   → 정해 둔 짧은 대답을 바로 한다 (미리 합성해 둠). 사람도 "ㅇㅋ" 정도로 바로 받는다
                    said = new SpeechResult { action = "radio", say = ruleAck[UnityEngine.Random.Range(0, ruleAck.Length)], tone = "평범", quickChatId = -1,
                                              reason = "지시 바로 대답", model = "rule", mode = "tobe", newFacts = new MemoryFact[0], order = "none" };
                }
                else
                {
                    bool done = false, fillerTried = false;
                    StartCoroutine(GenerateThen(situation, heard, r => said = r, e => err = e, () => done = true, PreSynth));
                    while (!done)
                    {
                        // 생각이 길어지면(평소 1~1.5초) 사람처럼 "음..." 하고 먼저 입을 연다 → 본론은 이어서 (말 없는 공백이 줄어든다)
                        if (!fillerTried && sw.Elapsed.TotalSeconds >= thinkFillerSec)
                        {
                            fillerTried = true;
                            if (UnityEngine.Random.value < 0.85f) { pre = BeginThinkFiller(near); if (pre) preAt = asrMs + sw.ElapsedMilliseconds; }
                        }
                        yield return null;
                    }
                }
                if (err != null)
                {
                    if (pre) injector.CloseStream();
                    l2 = "LLM 실패: " + Short(err); Debug.LogWarning("[BotVoice] " + l2);
                    MarkServerDown("LLM", err);
                    info.action = "실패";
                    yield break;
                }
                ServerUp();
                info.llmMs = sw.ElapsedMilliseconds; info.action = said.action; info.say = said.say;
                info.canned = said.model == "canned" || (said.reason ?? "").Contains("비상");
                if (info.canned && ruleAck != null && heard != null && heard == ruleHeard)
                {
                    // 지시·부탁은 이미 알아듣고 움직이는 중이다 → "잘 안 들렸어"라고 하면 말과 행동이 어긋난다
                    said.action = "radio"; said.say = ruleAck[UnityEngine.Random.Range(0, ruleAck.Length)]; said.reason = "규칙 대답 (LLM 응답 없음)";
                    info.action = said.action; info.say = said.say;
                }
                l2 = $"[{llm.PersonaName}] ({why}) → {said.action} \"{said.say}\"  ({said.reason})  LLM {sw.ElapsedMilliseconds}ms";
                Debug.Log("[BotVoice] " + l2 + "  | 상황: " + situation);
                if (heard != null && heard != ruleHeard && !info.canned) ApplyLlmOrder(said.order, speakerSlot, heard);   // 말 규칙이 놓친 지시
                // ── 말과 행동을 맞춘다 (11/26) ──
                // "잠깐만 나중에 말해", "나 바빠" 라고 해 놓고 계속 서서 쳐다보면 말과 행동이 어긋난다 → 말하면서 바로 하던 일로 돌아간다
                // "싫어 네가 가" 라고 해 놓고 시킨 데로 가면 이상하다 → 규칙으로 받은 지시도 취소한다 (기다려·못 움직임은 제외)
                // Gemini 가 안 될 때의 비상 대사("잠깐만, 나중에 말해줘")도 마찬가지 — 말해 놓고 서서 쳐다보면 어색하다
                if (info.canned) { string local = LocalAnswer(heard); if (local != null) { said.say = local; said.reason = "Gemini 안 됨 → 상태로 대답"; info.say = local; } }
                bool leave = said.action == "radio" && (said.engage == "leave" || BrushOffRe.IsMatch(said.say ?? ""));
                bool refuse = !info.canned && said.action == "radio" && (said.order == "cancel" || RefuseRe.IsMatch(said.say ?? ""));
                if (refuse && heard != null && heard == ruleHeard && ruleAck != null) { DropOrderFrom(speakerSlot, said.say); LiftBan(said.say); }
                if (leave)
                {
                    if (near) Attend(speakerSlot, 0.1f, true);   // 멈춤을 바로 푼다 — 걸어가면서 말한다
                    if (bot != null && bot.Context != null) bot.Context.Rethink = true;
                    talkLinger = 0f;
                    Debug.Log($"[BotVoice] [{Persona}] 대화 안 이어감 (\"{said.say}\", {(said.engage == "leave" ? "LLM 판단" : "말투")}) → 하던 일로");
                }
                else if (near && !goNow) Attend(speakerSlot, 6f);   // 목소리를 만드는 동안에도 계속 본다 (털라는 지시를 받았으면 서 있지 않고 간다)
                bool ruled = said.model == "rule";   // 바로 하는 대답은 필러("어...")를 앞에 붙이지 않는다 — "어... 어 멈출게"가 되고 잘리면 "어..."만 들렸다
                yield return Speak(said, sw, asrMs, !pre && !ruled, near, pre, preAt);
                info.spoke = lastSpoke; info.totalMs = asrMs + sw.ElapsedMilliseconds;
                // 말하는 동안은 계속 보고, 끝나면 조금 더 기다린다 (상대가 이어서 말할 수 있다). 아무 말 안 하기로 했으면 금방 하던 일로
                if (near && !leave && !goNow) { Attend(speakerSlot, lastSpoke ? lastSpeechSec + talkLinger : 1.2f, true); talkLinger = TalkLingerSec; }
                if (leave) talkLinger = TalkLingerSec;
                if (lastSpoke && !leave) partners[speakerSlot] = new Partner { bot = this, until = Time.realtimeSinceStartup + PartnerKeepSec };
            }
            finally
            {
                busy = false;
                lastResult = info.spoke ? $"<color=#6f6>→ {info.persona}({info.why}): \"{info.say}\"  {info.totalMs / 1000f:0.0}초</color>"
                           : info.action == "radio" ? $"<color=#ff6>→ {info.persona} 대답을 만들었지만 못 보냄 ({info.why})</color>"
                           : $"<color=#ff6>→ {info.persona} 조용히 있기로 함 ({info.why}, {info.action})</color>";
                var h = Replied; if (h != null) h(info);
            }
        }

        /// <summary>서버 판단(radio / quickchat / silent)을 실행. radio 는 TTS 를 기다리는 동안 필러로 먼저 입을 연다</summary>
        bool lastSpoke;
        IEnumerator Speak(SpeechResult said, Stopwatch sw, long asrMs, bool allowFiller, bool near = false, bool preStreamed = false, long preAt = -1)
        {
            lastSpoke = false;
            long llmMs = sw.ElapsedMilliseconds;
            bool quiet = said == null || said.action != "radio" || string.IsNullOrWhiteSpace(said.say);
            if (preStreamed && quiet && said != null)
            {
                // "음..." 으로 입을 열었는데 할 말이 없기로 했다 → "어..."만 하고 끊기면 어색하다. 짧게 마무리한다 (11/26)
                string closer = Closers[UnityEngine.Random.Range(0, Closers.Length)];
                float[] cp = null; int cr = 0;
                yield return tts.Synthesize(closer, (p, sr, ms) => { cp = p; cr = sr; }, e => { });
                if (cp != null && injector.Append(cp, cr, true)) { Remember(closer, near); lastSpoke = true; lastSpeechSec = cp.Length / (float)cr; l3 = "필러 뒤 마무리: " + closer; }
                else injector.CloseStream();
                yield break;
            }
            if (quiet || (!near && body.State.radioChannel == PlayerState.RadioNone))
            {
                if (preStreamed) injector.CloseStream();   // "음..." 하고 말았다 (사람도 그렇다)
                if (said == null) yield break;
                l3 = quiet ? "조용히 있음" : "무전기가 없어서 무전으로는 말 안 함 (상점에서 사야 한다)";   // 퀵챗은 없앴다 (11/13) / 무전기 (11/25)
                yield break;
            }

            // 규칙: 쿨다운 중이면 바로는 못 말한다 (사람과 같음) → TTS 는 먼저 만들어 두고, 쿨다운이 끝나면 말한다
            // 가까이 말은 규칙 없음 (사람이 V 없이 말하는 것과 같다)
            string deny = "";
            var pol = near ? null : Policy;
            bool canNow = pol == null || pol.CanTransmit(Slot, Now, out deny);

            float[] voicePcm = null; int rate = 0; bool ttsDone = false; string err = null;
            float ttsStart = Time.realtimeSinceStartup;
            StartCoroutine(RunTtsOrPre(said.say, (p, sr) => { voicePcm = p; rate = sr; }, e => err = e, () => ttsDone = true));
            if (allowFiller && fillers.Count == 0 && !fillersLoading) StartCoroutine(PrepareFillers());   // 서버가 나중에 켜진 경우 다음부터

            bool wantFiller = canNow && allowFiller && useFiller && fillers.Count > 0 && UnityEngine.Random.value < fillerChance;
            float fillerAt = Mathf.Max(0f, ttsAvgSec - fillerLeadSec);
            bool streaming = preStreamed; long firstSoundAt = preStreamed ? preAt : -1;
            while (!ttsDone)
            {
                if (wantFiller && !streaming && Time.realtimeSinceStartup - ttsStart >= fillerAt)
                {
                    var f = fillers[UnityEngine.Random.Range(0, fillers.Count)];
                    DenyReason r0; float rem0;
                    streaming = injector.BeginStream(f.pcm, f.rate, true, maxWaitSec, out r0, out rem0, near);
                    if (streaming) firstSoundAt = asrMs + sw.ElapsedMilliseconds;
                    wantFiller = false;
                }
                yield return null;
            }
            ttsAvgSec = Mathf.Lerp(ttsAvgSec, Time.realtimeSinceStartup - ttsStart, 0.3f);
            if (err != null)
            {
                if (streaming) injector.CloseStream();
                l3 = "TTS 실패: " + Short(err); MarkServerDown("TTS", err); Debug.LogWarning("[BotVoice] " + l3);
                yield break;
            }
            if (!streaming && pol != null)
            {
                float w0 = Time.realtimeSinceStartup;
                while (!pol.CanTransmit(Slot, Now, out deny))
                {
                    if (Time.realtimeSinceStartup - w0 > maxCooldownWaitSec) { l3 = "쿨다운이 안 끝나서 말 안 함: " + deny; yield break; }
                    l3 = "무전 쿨다운 끝나길 기다리는 중…";
                    yield return null;
                }
            }
            if (!streaming)
            {
                // 11/30: 앞에 하던 말이 아직 나가는 중이면 끝날 때까지 잠깐 기다렸다 말한다 (예전: '송신 거부: Busy' 로 대답이 통째로 사라졌다)
                float wb = Time.realtimeSinceStartup;
                while (injector.IsInjecting && Time.realtimeSinceStartup - wb < 4f) yield return null;
            }
            long total = asrMs + sw.ElapsedMilliseconds;

            bool spoke;
            if (streaming) { spoke = injector.Append(voicePcm, rate, true); l3 = spoke ? $"필러 {firstSoundAt}ms → 본론 {total}ms" : $"필러 뒤 {maxWaitSec}초 넘겨 송신 닫힘"; }
            else
            {
                DenyReason reason; float remain;
                spoke = injector.Inject(voicePcm, rate, out reason, out remain, near);
                l3 = spoke ? $"{(near ? "가까이" : "무전")}  ASR {asrMs} + LLM {llmMs} + TTS {sw.ElapsedMilliseconds - llmMs}{(lastPreHit ? "(미리 만듦)" : "")} = {total}ms" : "송신 거부: " + reason;
            }
            if (spoke) Remember(said.say, near);
            lastSpoke = spoke;
            lastSpeechSec = spoke && voicePcm != null && rate > 0 ? voicePcm.Length / (float)rate : 0f;
            Debug.Log("[BotVoice] " + l3);
        }

        // ── 대답 빠르게 (11/25 v2) ──
        [Tooltip("생각(LLM)이 이 시간(초)보다 길어지면 \"음...\" 같은 필러로 먼저 입을 연다")] public float thinkFillerSec = 0.6f;   // 11/27: 1.1 → 0.8, 11/30: → 0.6 (대답이 늦다는 말 — 첫 소리를 더 일찍)
        [Range(0.5f, 4f)] [Tooltip("봇 목소리 크기 (변환을 마친 소리에 곱한다. 1 = 그대로). 11/26: 2 → 3 — 경기 브금과 비슷한 크기로")] public float botVoiceGain = 3f;
        static readonly Regex AskRe = new Regex(@"\?|어디|뭐|왜|누구|언제|어떻게|몇|무슨|어때|있어\s*$|했어\s*$|알아\s*$");

        static readonly Regex RadioCheckRe = new Regex(@"(들려|들리냐|들리니|들림|들리는\s*사람|잘\s*들|무전\s*(돼|되|됨|되냐))\s*[?？.!~]*\s*$");
        static readonly Regex NameAskRe = new Regex(@"(이름|성함)\s*(이|은|는)?\s*(뭐|머|뭔|뭐야|뭐냐|뭐였)|너\s*(누구|누군)(야|냐|니|지)?\s*[?？]*\s*$");
        static readonly string[] RadioOk = { "어 들림", "ㅇㅇ 잘 들려", "들려", "어 잘 들림", "ㅇㅇ 들림" };

        // 11/26: 인사·고마움·칭찬·사과·확인 — 말 전체가 이것뿐일 때만 (이름 부르기·느낌표는 빼고 본다). 다른 말이 섞이면 LLM 으로
        static readonly Regex GreetRe = new Regex(@"^(안녕(하세요|하십니까)?|안뇽|하이|하잉|ㅎㅇ|헬로|hi|hello|반가워(요)?|반갑다|방가)$");
        static readonly Regex ThanksRe = new Regex(@"^(고마워(요)?|고맙다|고마웡|땡큐|땡스|감사(해|해요|합니다)?|고맙습니다|ㄱㅅ|thx|thanks|thank you)$");
        static readonly Regex PraiseRe = new Regex(@"^(잘했어|잘했다|잘한다|나이스|굿|굿굿|오 굿|최고|짱|대박|good|nice)$");
        static readonly Regex SorryRe = new Regex(@"^(미안|미안해|미안미안|ㅈㅅ|죄송|죄송해요|죄송합니다|쏘리|sorry)$");
        static readonly Regex ConfirmRe = new Regex(@"^(알겠지|알았지|이해했지|알지|오케이|오키|ok|okay)$");
        static readonly string[] SayGreet = { "어 안녕", "하이", "오 안녕", "어 반가워", "안녕안녕" };
        static readonly string[] SayThanks = { "뭘", "에이 뭘", "별거 아냐", "어 뭘 이런 걸로" };
        static readonly string[] SayPraise = { "오 고마워", "그치", "당연하지", "헤헤 고마워" };
        static readonly string[] SaySorry = { "괜찮아", "아냐 괜찮아", "됐어 괜찮아", "어 괜찮아" };
        static readonly string[] SayConfirm = { "어 알겠어", "응 알았어", "오케이", "응응 알겠어" };
        static readonly Regex CallWordRe = new Regex(@"^(야|어|아|오|저기|얘들아|다들|애들아)\s+|\s+(야|아)$");
        string lastQuick;

        string Pick(string[] pool)
        {
            string s = pool[UnityEngine.Random.Range(0, pool.Length)];
            if (s == lastQuick && pool.Length > 1) s = pool[(Array.IndexOf(pool, s) + 1 + UnityEngine.Random.Range(0, pool.Length - 1)) % pool.Length];
            return lastQuick = s;
        }

        /// <summary>이름 부르기·느낌표·"야" 등을 뺀 맨 말 ("수아야 고마워!" → "고마워")</summary>
        string Bare(string heard)
        {
            string t = (heard ?? "").Trim().TrimEnd('?', '？', '!', '.', '~', ' ', ',').ToLowerInvariant();
            if (!string.IsNullOrEmpty(Persona))
            {
                string n = Persona.ToLowerInvariant();
                foreach (var v in new[] { Vocative(Persona).ToLowerInvariant(), n + "이", n })
                {
                    if (t.StartsWith(v)) { t = t.Substring(v.Length).TrimStart(' ', ','); break; }
                    if (t.EndsWith(v)) { t = t.Substring(0, t.Length - v.Length).TrimEnd(' ', ','); break; }
                }
            }
            // 12/1: 내 번호로 부른 말도 뺀다 ("4번아 고마워" → "고마워", "야 4번!" → ""). 남의 번호는 그대로 둔다 ("3번 어디야"는 3번 얘기)
            int myNum = body != null ? NumberOf(body.State) : 0;
            for (int k = 0; myNum > 0 && k < 3; k++)
            {
                string u = NumCallStripRe.Replace(t, mt => NumOfToken(mt.Value) == myNum ? "" : mt.Value).Trim(' ', ',', '!', '?', '.', '~');
                if (u == t) break;
                t = u;
            }
            for (int k = 0; k < 2; k++) t = CallWordRe.Replace(t, "").Trim(' ', ',', '!', '?', '.', '~');
            return t;
        }

        public static bool QuickSmallTalk = true;
        /// <summary>답이 정해진 짧은 말 → 바로 할 대답 (없으면 null). 길거나 다른 말이 섞이면 LLM 으로</summary>
        string QuickReply(string heard)
        {
            if (string.IsNullOrEmpty(heard) || heard.Length > 16 || (heard == ruleHeard && ruleAck != null)) return null;
            if (RadioCheckRe.IsMatch(heard) && !heard.Contains("어디")) return RadioOk[UnityEngine.Random.Range(0, RadioOk.Length)];
            if (NameAskRe.IsMatch(heard) && !string.IsNullOrEmpty(Persona))
            {
                string n = Persona;
                string[] say = { "나 " + n, n + (Batchim(n) ? "이야" : "야"), n + "인데 왜", "나? " + n };
                return say[UnityEngine.Random.Range(0, say.Length)];
            }
            if (NumCalledBare(heard)) return Pick(SayCalled);   // 12/1: "4번!" 하고 번호만 부름 → 바로 "왜?" (쳐다보는 건 대답할 봇으로 뽑힐 때 이미 한다)
            if (!QuickSmallTalk) return null;
            string b = Bare(heard);
            if (b.Length == 0 || b.Length > 10) return null;
            if (GreetRe.IsMatch(b)) return Pick(SayGreet);
            if (ThanksRe.IsMatch(b)) return Pick(SayThanks);
            if (PraiseRe.IsMatch(b)) return Pick(SayPraise);
            if (SorryRe.IsMatch(b)) return Pick(SaySorry);
            if (ConfirmRe.IsMatch(b)) return Pick(SayConfirm);
            return null;
        }

        static bool Batchim(string word)
        {
            if (string.IsNullOrEmpty(word)) return false;
            char c = word[word.Length - 1];
            return c >= 0xAC00 && c <= 0xD7A3 && (c - 0xAC00) % 28 != 0;
        }

        /// <summary>부를 때 ("수아야", "지훈아", 영어 닉네임은 그대로)</summary>
        static string Vocative(string name)
        {
            if (string.IsNullOrEmpty(name)) return "야";
            char c = name[name.Length - 1];
            if (c < 0xAC00 || c > 0xD7A3) return name;
            return name + (Batchim(name) ? "아" : "야");
        }

        /// <summary>규칙으로 알아들은 짧은 지시인가 → LLM 을 기다리지 않고 정해 둔 대답을 바로 한다. 질문이 섞이면 LLM 으로 (대답할 내용이 있다)</summary>
        bool QuickAck(string heard)
        {
            return ruleAck != null && ruleAck.Length > 0 && heard != null && heard == ruleHeard && heard.Length <= (ruleAckLong ? 90 : 32) && !AskRe.IsMatch(heard);
        }

        IEnumerator GenerateThen(string situation, string heard, Action<SpeechResult> ok, Action<string> fail, Action done, Action<string> early = null)
        {
            preSay = null;
            try { yield return llm.Generate(situation, heard, history.ToArray(), ok, fail, early); }
            finally { done(); }
        }

        // ── 미리 합성 (11/26): LLM 대답을 흘려받다가 대사가 먼저 나오면, 나머지(지시·engage)를 받는 동안 목소리부터 만든다 ──
        string preSay; float[] prePcm; int preRate; bool preDone;
        public static bool UsePreSynth = true;

        void PreSynth(string say)
        {
            if (!UsePreSynth || string.IsNullOrWhiteSpace(say)) return;
            preSay = say; prePcm = null; preRate = 0; preDone = false;
            string mine = say;
            StartCoroutine(RunTts(say, (p, sr) => { if (preSay == mine) { prePcm = p; preRate = sr; } }, e => { }, () => { if (preSay == mine) preDone = true; }));
        }

        /// <summary>미리 만든 목소리가 이 대사면 그걸 쓰고(기다렸다가), 아니면 새로 만든다</summary>
        IEnumerator RunTtsOrPre(string text, Action<float[], int> ok, Action<string> fail, Action done)
        {
            if (preSay != null && preSay == text)
            {
                float w0 = Time.realtimeSinceStartup;
                while (!preDone && preSay == text && Time.realtimeSinceStartup - w0 < 5f) yield return null;
                if (preDone && prePcm != null && preSay == text) { var p = prePcm; int sr = preRate; preSay = null; lastPreHit = true; ok(p, sr); done(); yield break; }
            }
            preSay = null; lastPreHit = false;
            yield return RunTts(text, ok, fail, done);
        }
        bool lastPreHit;

        /// <summary>생각하는 동안 필러로 송신을 연다 (본론은 Speak 가 이어 붙인다). 무전이면 무전기가 있고 지금 보낼 수 있을 때만</summary>
        bool BeginThinkFiller(bool near)
        {
            if (!useFiller || fillers.Count == 0) return false;
            if (!near)
            {
                if (body.State.radioChannel == PlayerState.RadioNone) return false;
                string deny; var pol = Policy;
                if (pol != null && !pol.CanTransmit(Slot, Now, out deny)) return false;
            }
            var f = fillers[UnityEngine.Random.Range(0, fillers.Count)];
            DenyReason r0; float rem0;
            return injector.BeginStream(f.pcm, f.rate, true, maxWaitSec, out r0, out rem0, near);
        }

        IEnumerator RunTts(string text, Action<float[], int> ok, Action<string> fail, Action done)
        {
            yield return tts.Synthesize(text, (p, sr, ms) => ok(p, sr), fail);
            done();
        }

        // ── 11/28: 스피커 되울림 거르기 ──
        // 가까이 말을 막던 반이중을 껐다(디스코드처럼 겹쳐 말하기). 스피커를 쓰면 봇 목소리가 사람 마이크로 다시 들어가
        // "사람이 한 말"로 받아써진다 → 봇이 자기 말에 또 대답하는 되울림. 방금(10초 안) 봇이 한 말과 거의 같은 받아쓰기는 무시한다.
        struct Said { public string norm; public float at; }
        static readonly List<Said> botSaid = new List<Said>();
        const float EchoWindowSec = 10f;

        static string NormEcho(string s)
        {
            var sb = new StringBuilder(s.Length);
            foreach (char c in s) if (char.IsLetterOrDigit(c)) sb.Append(char.ToLowerInvariant(c));
            return sb.ToString();
        }

        /// <summary>글자 두 개씩 묶어 겹치는 정도 (dice) 와 들은 말이 봇 말 안에 들어 있는 정도</summary>
        static void EchoScore(string heard, string said, out float dice, out float inSaid)
        {
            dice = inSaid = 0f;
            if (heard.Length < 2 || said.Length < 2) { if (heard.Length > 0 && heard == said) dice = inSaid = 1f; return; }
            var bag = new Dictionary<int, int>();
            for (int i = 0; i + 1 < said.Length; i++) { int k = said[i] * 65536 + said[i + 1]; int c; bag.TryGetValue(k, out c); bag[k] = c + 1; }
            int hit = 0;
            for (int i = 0; i + 1 < heard.Length; i++)
            {
                int k = heard[i] * 65536 + heard[i + 1]; int c;
                if (bag.TryGetValue(k, out c) && c > 0) { hit++; bag[k] = c - 1; }
            }
            dice = 2f * hit / ((heard.Length - 1) + (said.Length - 1));
            inSaid = hit / (float)(heard.Length - 1);
        }

        /// <summary>방금 봇이 한 말이 스피커 → 마이크로 다시 들어온 것인가</summary>
        static bool IsBotEcho(string heardText, out string ofWhat)
        {
            ofWhat = null;
            string h = NormEcho(heardText);
            if (h.Length == 0) return false;
            float t = Time.realtimeSinceStartup;
            botSaid.RemoveAll(x => t - x.at > EchoWindowSec);
            foreach (var x in botSaid)
            {
                EchoScore(h, x.norm, out float dice, out float inSaid);
                if (dice >= 0.6f || (inSaid >= 0.8f && h.Length >= 6)) { ofWhat = x.norm; return true; }
            }
            return false;
        }

        void Remember(string said, bool near = false)
        {
            if (!string.IsNullOrEmpty(said)) { botSaid.Add(new Said { norm = NormEcho(said), at = Time.realtimeSinceStartup }); if (botSaid.Count > 24) botSaid.RemoveAt(0); }
            history.Add(said); if (history.Count > 5) history.RemoveAt(0);
            AddRadio(said, body.State.radioChannel == PlayerState.RadioThief, Slot, "", near, Pos);   // 같은 편 봇들도 들은 것으로 (가까이 말은 근처 봇만)
        }

        static void AddRadio(string text, bool thiefSide, int slot, string to = "", bool near = false, Vector3 pos = default(Vector3))
        {
            radioLog.Add(new RadioLine { text = text, at = Time.realtimeSinceStartup, thiefSide = thiefSide, slot = slot, to = to ?? "", near = near, pos = pos });
            if (radioLog.Count > 16) radioLog.RemoveAt(0);
        }

        // ── 서버 상태 ──
        /// <summary>연결 자체가 안 될 때만 "서버 없음"으로 본다 (LLM 이 느린 건 해당 없음). true = 연결 실패였음</summary>
        static bool MarkServerDown(string what, string err)
        {
            if (string.IsNullOrEmpty(err)) return false;
            string e = err.ToLowerInvariant();
            bool conn = e.Contains("cannot connect") || e.Contains("connection refused") || e.Contains("failed to connect") || e.Contains("could not connect") || e.Contains("couldn't connect");
            if (!conn) return false;
            serverDownUntil = Time.realtimeSinceStartup + ServerRetrySec;
            bool relaunch = autoStart && SpeechServerLauncher.Current != SpeechServerLauncher.State.Failed;
            if (!serverWarned)
            {
                serverWarned = true;
                Debug.LogWarning($"[BotVoice] SpeechAI 서버 연결 안 됨({what}) → 퀵챗으로만 반응" + (relaunch ? ", 서버 다시 켜는 중" : $" {ServerRetrySec:0}초. 켜기: SpeechAI/start_server.bat"));
            }
            if (relaunch) SpeechServerLauncher.EnsureRunning(serverDir);   // 꺼진 서버면 다시 켠다 (켜는 중이면 아무것도 안 함)
            return true;
        }

        static void ServerUp() { serverDownUntil = -1f; serverWarned = false; }

        /// <summary>서버가 다 켜졌다 → 바로 대답 가능, 필러는 지금 합성</summary>
        static void OnServerReady()
        {
            ServerUp();
            foreach (var b in All)
                if (b != null && b.isActiveAndEnabled && b.fillers.Count == 0) b.StartCoroutine(b.PrepareFillers());
        }

        /// <summary>게임 상황 → LLM 에 줄 문장. 잠입 경찰은 도둑으로 말한다 (정체 유지). skip = 지금 대답할 그 말 (중복 방지)</summary>
        string Situation(string skip)
        {
            var me = body.State;
            var ctx = bot != null ? bot.Context : null;
            var sb = new StringBuilder();
            sb.Append(me.ActsAsThief ? "도둑. " : "경찰. ");
            string where = WhereAmI();
            if (where.Length > 0) sb.Append("위치: ").Append(where).Append(". ");
            string doing = Doing(ctx);
            if (doing.Length > 0) sb.Append("지금 ").Append(doing).Append(". ");
            if (ctx != null && ctx.Talking && (BotBrain.Normal(ctx) || me.condition == PlayerCondition.Jailed) && !body.IsHolding) sb.Append("(동료가 옆에서 말을 걸어서 잠깐 멈춰 서서 그 동료를 보고 있음.) ");
            if (me.HasLoot) sb.Append(me.carried.Count == 1 ? "장물 하나 들고 있음. " : "장물 여러 개 들고 있음. ");
            if (ctx != null && ctx.Now < ctx.ContestUntil) sb.Append("(같은 편 동료가 털고 있는 장물 자리를 내가 하겠다고 비켜 달라고 해 놓고 옆에서 기다리는 중.) ");
            if (ctx != null && ctx.SideSign != 0 && ctx.Now < ctx.SideUntil)   // 12/1: 나중에 "뭐해?"에도 말이 맞게
                sb.Append("동료와 ").Append(ctx.SideZoneName).Append(" 장물을 나눠 털기로 함 (나는 ").Append(ctx.SideSign > 0 ? "오른쪽" : "왼쪽").Append(", 동료는 ").Append(ctx.SideSign > 0 ? "왼쪽" : "오른쪽").Append("). ");
            string bans = BansText(ctx);
            if (bans.Length > 0) sb.Append("동료가 하지 말라고 해서 안 하는 것: ").Append(bans).Append(". ");   // 11/27 v2: 나중에 물어도 말이 어긋나지 않게
            if (ctx != null && ctx.WantItem != ItemId.None && ctx.Now < ctx.WantItemUntil)   // 11/29: 사 오라는 부탁을 어떻게 하기로 했는지
                sb.Append("동료 부탁: ").Append(ItemName(ctx.WantItem)).Append(" 사기").Append(ctx.WantSaving ? " (돈 모자라서 장물 털어 돈 모으는 중)" : ctx.WantDeferred ? " (하던 장물 먼저 털고 아지트 갈 때 살 거임)" : " (상점 가는 중)").Append(". ");
            switch (me.condition)
            {
                case PlayerCondition.Jailed: sb.Append("유치장에 갇혀 있음. "); break;
                case PlayerCondition.Cuffed: sb.Append("수갑에 묶여 있음. "); break;
                case PlayerCondition.Downed: sb.Append("쓰러져 있음. "); break;
                case PlayerCondition.Stunned: sb.Append("기절 상태. "); break;
            }
            if (me.ActsAsThief)   // 숫자로 주면 봇이 "경찰 1명 있어"처럼 그대로 읽는다 → 말로 준다
            {
                int cops = CountCops(ctx);
                sb.Append(cops == 0 ? "경찰은 안 보임. " : cops == 1 ? "근처에 경찰 하나 보임. " : "근처에 경찰 여럿 보임. ");
            }
            var m = MatchManager.Instance;
            // 11/25 v2: "경찰 어디 있어?"·"민수 어때?"에 구체적으로 대답하게 — 마지막으로 본 경찰(무전으로 들은 것 포함)과 동료 상황
            if (me.ActsAsThief && ctx != null && CountCops(ctx) == 0)
            {
                var cop = Tactics.NearestRemembered(ctx, Tactics.IsPoliceLooking, 90f);
                if (cop != null) sb.Append("경찰을 마지막으로 본 곳: ").Append(PlaceOf(cop.info.position)).Append(" (").Append(Mathf.RoundToInt(ctx.Now - cop.time)).Append("초 전). ");
            }
            string team = TeamStatus();
            if (team.Length > 0) sb.Append("동료 상황: ").Append(team).Append(". ");
            if (m != null && m.State != null) sb.Append("남은 시간 ").Append(Mathf.CeilToInt(m.State.remainSec / 60f)).Append("분.");

            // 최근 대화 — 같은 편 무전만, 90초 안, 6마디, 오래된 것부터. 내가 한 말 = "나", 남이 한 말 = "동료"
            // (누가 했는지 이름은 붙이지 않는다 — 무전은 화자 표시가 없다). 지금 대답할 말은 heard 로 따로 가므로 한 번 뺀다
            var lines = new List<string>();
            float t = Time.realtimeSinceStartup;
            bool skipped = false;
            for (int i = radioLog.Count - 1; i >= 0 && lines.Count < 6; i--)
            {
                var r = radioLog[i];
                if (t - r.at > 90f) break;
                // 무전은 같은 채널만 들린다 (11/25: 무전기가 없으면 아무 무전도 못 듣는다). 가까이 말은 편과 상관없이 들린다
                if (!r.near && r.slot != Slot && (me.radioChannel == PlayerState.RadioNone || r.thiefSide != (me.radioChannel == PlayerState.RadioThief))) continue;
                if (r.near && r.slot != Slot && !HearsNearAt(r.pos)) continue;   // 멀리서 한 가까이 말은 못 들었다
                if (!skipped && skip != null && r.slot != Slot && r.text == skip) { skipped = true; continue; }
                string who = r.slot == Slot ? "나" : (r.near ? "동료(옆에서)" : "동료");
                if (r.slot != Slot && r.to.Length > 0) who += r.to == Persona ? "(→나)" : $"(→{r.to})";   // 남한테 한 말에 대신 대답하지 않게
                lines.Add(who + ": " + r.text);
            }
            if (lines.Count > 0) { lines.Reverse(); sb.Append(" 최근 대화(오래된 것부터): ").Append(string.Join(" / ", lines)).Append('.'); }
            return sb.ToString();
        }

        /// <summary>같은 편 동료 중 눈에 띄는 상황만 ("민수 유치장에 갇힘, 수아 장물 들고 있음"). 같은 편은 무전·팀 패널로 서로 안다고 본다</summary>
        string TeamStatus()
        {
            var m = MatchManager.Instance;
            if (m == null || m.State == null || body == null) return "";
            var parts = new List<string>();
            foreach (var p in m.State.players)
            {
                if (p == null || p.slot == Slot || !SameSide(p)) continue;
                string n = NameOfSlot(p.slot);
                switch (p.condition)
                {
                    case PlayerCondition.Jailed: parts.Add(n + " 유치장에 갇힘"); break;
                    case PlayerCondition.Cuffed: parts.Add(n + " 수갑 차고 잡혀 있음"); break;
                    case PlayerCondition.Downed: parts.Add(n + " 쓰러져 있음"); break;
                    default: if (p.HasLoot) parts.Add(n + " 장물 들고 있음"); break;
                }
                if (parts.Count >= 3) break;
            }
            return string.Join(", ", parts);
        }

        /// <summary>"어디야?"에 게임 안 장소로 대답하게: 구역 안이면 "은행 안", 아니면 가장 가까운 구역 기준</summary>
        string WhereAmI() { return body != null ? PlaceOf(body.transform.position) : ""; }

        /// <summary>위치 → "은행 안" / "은행 근처" / "은행에서 80m쯤 떨어진 길" (팀원 패널도 쓴다)</summary>
        public static string PlaceOf(Vector3 p)
        {
            var m = MatchManager.Instance;
            if (m == null || m.zones == null) return "";
            string bestName = null; float bestDist = float.MaxValue;
            foreach (var z in m.zones)
            {
                if (z == null || string.IsNullOrEmpty(z.displayName)) continue;
                if (z.Contains(p)) return z.displayName + " 안";
                Vector3 d = p - z.anchor; d.y = 0f;
                if (d.magnitude < bestDist) { bestDist = d.magnitude; bestName = z.displayName; }
            }
            if (bestName == null) return "";
            return bestDist < 60f ? bestName + " 근처" : $"{bestName}에서 {Mathf.RoundToInt(bestDist / 10f) * 10}m쯤 떨어진 길";
        }

        static string Short(string s) => string.IsNullOrEmpty(s) ? "" : (s.Length > 90 ? s.Substring(0, 90) + "…" : s);

        // ── 진단 HUD (오른쪽 아래, 크게). 첫 봇이 전부 그린다 ──
        GUIStyle style;
        void OnGUI()
        {
            if (cfg == null || !cfg.debugHud || !VoiceDebugHud.Visible || All.Count == 0 || All[0] != this) return;   // Y 키로 숨김
            float s = Mathf.Max(1.3f, Screen.height / 600f);
            GUI.matrix = Matrix4x4.TRS(Vector3.zero, Quaternion.identity, new Vector3(s, s, 1f));
            if (style == null) style = new GUIStyle(GUI.skin.label) { fontSize = 14, richText = true, wordWrap = true };
            var sb = new StringBuilder();
            if (lastMine.Length > 0) sb.AppendLine($"<b>내 말</b> {lastMine}   {lastResult}");
            sb.Append(SpeechBackend.InGame ? "<b>봇 음성</b>  게임 내 AI  " : "<b>봇 음성</b>  SpeechAI 127.0.0.1:8765  ");
            if (SpeechServerLauncher.Waiting) sb.AppendLine($"<color=#ff6>{SpeechServerLauncher.Status}</color>");
            else if (SpeechServerLauncher.Current == SpeechServerLauncher.State.Failed) sb.AppendLine($"<color=#f66>{SpeechServerLauncher.Status}</color>");
            else if (ServerDown) sb.AppendLine("<color=#f66>서버 연결 안 됨 → 퀵챗으로만</color>");
            else sb.AppendLine("<color=#6f6>서버 OK</color>");
            foreach (var b in All)
            {
                string state = !b.Active ? "<color=#999>사람 조작/비활성</color>" : !b.Connected ? "<color=#f66>릴레이 연결 중</color>"
                    : (b.injector != null && b.injector.IsInjecting) ? (b.injector.LastProximity ? "<color=#6f6>가까이 말하는 중</color>" : "<color=#6f6>무전 중</color>")
                    : b.busy ? "<color=#ff6>대답 만드는 중</color>" : "듣는 중";
                sb.AppendLine($"<b>슬롯 {b.Slot} {b.Persona}</b> ({b.RoleLabel}) {state}   {b.l1}");
                if (!string.IsNullOrEmpty(b.l2)) sb.AppendLine("   " + b.l2);
                if (!string.IsNullOrEmpty(b.l3)) sb.AppendLine("   " + b.l3);
            }
            var content = new GUIContent(sb.ToString());
            float w = Screen.width / s - 24f;
            float h = style.CalcHeight(content, w);
            float y = Screen.height / s - h - 20f;
            var box = new Rect(8f, y - 6f, w + 8f, h + 12f);
            { Color __c = GUI.color; GUI.color = new Color(0.055f, 0.075f, 0.125f, 1f); GUI.DrawTexture(box, Texture2D.whiteTexture); GUI.color = __c; }   // 11/27: 배경 불투명 (뒤 화면이 비쳐 글자가 안 읽혔다)
            GUI.Label(new Rect(12f, y, w, h), content, style);
        }
    }
}
