using CTT.Voice.Relay;
using UnityEngine;

namespace CTT.Voice
{
    /// <summary>
    /// 에디터·호스트 PC 에서 릴레이를 게임 프로세스 안에 띄우는 컴포넌트.
    /// 배포 형태는 별도 프로세스(Tools/VoiceRelayServer)이며 같은 VoiceRelayCore 를 쓴다.
    /// 포트가 이미 사용 중이면(콘솔 릴레이가 떠 있으면) 새로 띄우지 않는다 (VOI-306).
    /// </summary>
    [DefaultExecutionOrder(-100)]
    public class VoiceRelayHost : MonoBehaviour
    {
        public int port = 27850;
        [Tooltip("개발용: 내 목소리도 나에게 되돌려 보낸다 (혼자 테스트·왕복 지연 측정)")]
        public bool echoToSender = true;

        VoiceRelayCore _core;
        public bool IsHosting => _core != null && _core.IsRunning;
        public int ConnectedCount => _core != null ? _core.ConnectedCount : 0;

        /// <summary>실제로 연 릴레이 포트 (0 = 이 프로세스가 열지 않음 → 설정값 사용)</summary>
        public static int ActivePort { get; private set; }

        void Awake()
        {
            ActivePort = 0;
            _core = new VoiceRelayCore { Log = msg => Debug.Log(msg) };
            if (_core.Start(port, echoToSender)) { ActivePort = port; return; }
            _core = null;
            // 포트가 다른 프로그램에 잡혀 있으면 (에디터의 이전 플레이 소켓이 안 풀리고 남은 경우 등 — 그 릴레이는 죽어 있어 '연결 중…'에서 멈춘다)
            // → 다음 빈 포트로 내 릴레이를 새로 연다. VoiceSystem·VoiceTunnel 은 ActivePort 로 접속한다.
            // 11/29: 예전엔 에디터에서만 이렇게 했다 → 같은 PC 에 Unity 에디터가 켜져 있으면 빌드의 음성·무전이 전부 안 됐다 (빌드도 똑같이 한다)
            for (int p = port + 1; p <= port + 9; p++)
            {
                var c = new VoiceRelayCore { Log = msg => { } };
                if (c.Start(p, echoToSender)) { _core = c; ActivePort = p; Debug.Log($"[Relay] 포트 {port} 가 다른 프로그램에 잡혀 있어 {p} 로 대신 시작 (echo={echoToSender})"); return; }
            }
            Debug.LogWarning($"[Relay] 포트 {port}~{port + 9} 가 모두 사용 중 — 음성 릴레이를 열지 못했습니다");
        }

        void Update()
        {
            if (_core != null) _core.EchoToSender = echoToSender;
        }

        void OnDestroy() => Shutdown();

        void Shutdown()
        {
            _core?.Dispose();
            _core = null;
        }

#if UNITY_EDITOR
        // 플레이 중에 스크립트가 다시 컴파일되면(도메인 리로드) OnDestroy 가 안 불려서 소켓이 남는다.
        // 그러면 다음 플레이에서 "포트 사용 중 → 기존 릴레이 사용"이 되는데 그 릴레이는 죽어 있어 '연결 중…'에서 멈춘다.
        // → 리로드 직전에 릴레이를 확실히 닫는다.
        void OnEnable()
        {
            UnityEditor.AssemblyReloadEvents.beforeAssemblyReload += Shutdown;
            UnityEditor.EditorApplication.playModeStateChanged += OnPlayMode;
        }
        void OnDisable()
        {
            UnityEditor.AssemblyReloadEvents.beforeAssemblyReload -= Shutdown;
            UnityEditor.EditorApplication.playModeStateChanged -= OnPlayMode;
            Shutdown();
        }
        void OnPlayMode(UnityEditor.PlayModeStateChange st) { if (st == UnityEditor.PlayModeStateChange.ExitingPlayMode) Shutdown(); }
#endif
    }
}
