using System.Text;
using UnityEngine;

namespace CTT.Voice
{
    /// <summary>
    /// 음성 경로 진단 HUD (게임 통합 확인용) — 마이크 → 변환 → 송신 → 수신 → 재생 중 어디서 소리가 끊기는지 한눈에.
    /// VoiceEngine 오브젝트에 VoiceSystem 과 같이 붙인다 (Facade.VoiceSystem 이 VoiceConfig.debugHud 가 켜져 있으면 붙임).
    /// 항상 크게 그린다 (1080p 기준 약 1.8배). 숨기기: 플레이 중 Y 키(봇 음성 패널도 같이), 또는 VoiceConfig.debugHud 를 끄거나 이 컴포넌트의 show 를 끈다.
    /// </summary>
    public class VoiceDebugHud : MonoBehaviour
    {
        public bool show = true;

        static int visible = -1;
        static bool releaseVisible;
        /// <summary>Y 키로 바꾸는 진단 패널 보이기 (음성 진단 + 봇 음성 공통, 11/18). 마지막 상태를 기억해서 다음 Play 에도 그대로</summary>
        public static bool Visible
        {
            get
            {
                // 11/29: 배포 빌드에서는 기본으로 안 보인다. 방장이 F1 개발자 메뉴의 "음성" 탭으로 켤 때만 (그 실행 동안만 기억)
                if (!UnityEngine.Debug.isDebugBuild) return releaseVisible;
                if (visible < 0) visible = PlayerPrefs.GetInt("CTT.VoiceDebugVisible", 1);
                return visible == 1;
            }
            set
            {
                if (!UnityEngine.Debug.isDebugBuild) { releaseVisible = value; return; }
                visible = value ? 1 : 0; PlayerPrefs.SetInt("CTT.VoiceDebugVisible", visible);
            }
        }

        VoiceSystem _v;
        AudioSource _src;
        GUIStyle _style;
        readonly StringBuilder _sb = new StringBuilder(1024);
        readonly float[] _out = new float[1024];

        // 보낸 소리 크기 (변환 후) — FrameSent 로 잰다
        float _sentPeak, _sentPeakHold;
        int _sentFrames, _sentFramesShown;
        float _nextSecond;

        void Awake()
        {
            _v = GetComponent<VoiceSystem>();
            _src = GetComponent<AudioSource>();
            if (_v != null) _v.FrameSent += OnSent;
        }

        void OnDestroy() { if (_v != null) _v.FrameSent -= OnSent; }

        void OnSent(float[] frame, uint seq, byte flags)
        {
            _sentFrames++;
            float peak = 0f;
            for (int i = 0; i < frame.Length; i++) { float a = frame[i] < 0 ? -frame[i] : frame[i]; if (a > peak) peak = a; }
            if (peak > _sentPeak) _sentPeak = peak;
        }

        void Update()
        {
            if (Time.unscaledTime >= _nextSecond)
            {
                _nextSecond = Time.unscaledTime + 1f;
                _sentFramesShown = _sentFrames; _sentFrames = 0;
                _sentPeakHold = _sentPeak; _sentPeak = 0f;
            }
        }

        static string Bar(float v, float max, int width = 20)
        {
            int n = Mathf.Clamp(Mathf.RoundToInt(v / max * width), 0, width);
            return "<color=#6f6>" + new string('█', n) + "</color><color=#444>" + new string('░', width - n) + "</color>";
        }

        static string OnOff(bool b, string on = "켜짐", string off = "꺼짐") => b ? "<color=#6f6>" + on + "</color>" : "<color=#f66>" + off + "</color>";

        void OnGUI()
        {
            if (!show || !Visible) return;
            float s = Mathf.Max(1.3f, Screen.height / 600f);
            GUI.matrix = Matrix4x4.TRS(Vector3.zero, Quaternion.identity, new Vector3(s, s, 1f));
            if (_style == null) _style = new GUIStyle(GUI.skin.label) { fontSize = 14, richText = true, wordWrap = false };

            _sb.Clear();
            _sb.AppendLine("<b>음성 진단</b>  (VoiceConfig.debugHud 로 숨김)");
            if (_v == null) { _sb.AppendLine("VoiceSystem 없음"); Draw(); return; }
            if (!_v.Initialized) { _sb.AppendLine("엔진 초기화 안 됨"); Draw(); return; }

            // ① 연결
            _sb.AppendLine($"① 릴레이  {OnOff(_v.Connected, "연결됨", "연결 중…")}  슬롯 {(_v.Connected ? _v.Slot.ToString() : "-")}   {_v.Config.relayHost}:{_v.Config.relayPort}   변환엔진 {_v.ActiveEngine}  가면 {_v.ActiveVoiceMask}");

            // ② 마이크
            string mic = _v.Mic != null ? (string.IsNullOrEmpty(_v.Mic.Device) ? "기본 장치" : _v.Mic.Device) + (_v.Mic.IsCapturing ? "" : "  <color=#f66>캡처 멈춤</color>") : "<color=#f66>없음</color>";
            _sb.AppendLine($"② 마이크  {mic}");
            _sb.AppendLine($"   입력 RMS {_v.LastRms:0.0000} {Bar(_v.LastRms, 0.1f)}  임계값 {_v.EffectiveThreshold:0.0000}  바닥 {_v.MicNoiseFloor:0.0000}");
            _sb.AppendLine($"   말함(VAD) {OnOff(_v.IsVoiced, "예", "아니오")}   게이트 {OnOff(_v.LlvcGateOpen, "열림", "닫힘")}   내 음높이 {_v.LlvcInputF0:0}Hz  이동 {_v.LlvcShiftSemitones:+0.0;-0.0}반음");

            var bea = _v.Beatrice;
            if (bea != null)
                _sb.AppendLine($"   Beatrice {bea.VoiceId}  목표 {bea.TargetF0:0}Hz  음높이 {(bea.Calibrated ? "보정됨" : "추정")}  블록({bea.BlockMs}ms) 신경망 {bea.AvgModelMs:0}ms + 합성 {bea.AvgSynthMs:0}ms{(bea.Ready ? "" : " (불러오는 중)")}  " +
                               (bea.Underruns > 0 ? $"<color=#fc6>끊김 {bea.Underruns}</color>" : "끊김 0") + (bea.DroppedBlocks > 0 ? $"  <color=#f66>버림 {bea.DroppedBlocks}</color>" : ""));

            // ③ 송신
            _sb.AppendLine($"③ 송신 {OnOff(_v.IsTransmitting, "송신 중", "대기")}   보낸 프레임 {_sentFramesShown}/초   보낸 소리 최대 {_sentPeakHold:0.000} {Bar(_sentPeakHold, 0.5f)}" + (_v.IsTransmitting && _sentFramesShown > 0 && _sentPeakHold < 0.01f ? "  <color=#f66>← 무음을 보내고 있음 (게이트/마이크)</color>" : ""));

            // ④ 수신
            _sb.Append("④ 수신  ");
            bool any = false;
            for (int i = 0; i < VoicePacket.MaxSlots; i++)
            {
                bool sp = _v.IsSpeakerActive(i);
                int buf = _v.BufferedMs(i);
                if (sp || buf > 0) { any = true; _sb.Append($"슬롯{i}: {(sp ? "<color=#6f6>재생 중</color>" : "버퍼")} {buf}ms   "); }
            }
            if (!any) _sb.Append("(없음)");
            _sb.AppendLine($"   왕복 {(_v.LastRoundTripMs >= 0 ? _v.LastRoundTripMs.ToString("0") + "ms" : "-")}");

            // ⑤ 출력
            float outRms = 0f;
            if (_src != null && _src.isPlaying)
            {
                _src.GetOutputData(_out, 0);
                double e = 0; for (int i = 0; i < _out.Length; i++) e += _out[i] * _out[i];
                outRms = Mathf.Sqrt((float)(e / _out.Length));
            }
            // 캐릭터마다 카메라·리스너가 있고 조작 중인 캐릭터 것만 켜져 있다 → 켜진 리스너를 찾는다 (예전엔 첫 번째 것을 봐서 '꺼짐'으로 잘못 보였음)
            AudioListener listener = null;
            foreach (var l in FindObjectsByType<AudioListener>()) if (l.isActiveAndEnabled) { listener = l; break; }
            string lis = listener != null ? $"{listener.gameObject.name} ({OnOff(true, "켜짐", "꺼짐")})" : "<color=#f66>켜진 리스너 없음</color>";
            _sb.AppendLine($"⑤ 출력  AudioSource {OnOff(_src != null && _src.isPlaying, "재생", "정지")} 볼륨 {(_src != null ? _src.volume : 0):0.00}×{_v.Config.voiceVolume:0.00}   출력 RMS {outRms:0.0000} {Bar(outRms, 0.1f)}");
            _sb.AppendLine($"   리스너 {lis}   마스터 볼륨 {AudioListener.volume:0.00}   {AudioSettings.outputSampleRate}Hz");
            Draw();
        }

        void Draw()
        {
            var content = new GUIContent(_sb.ToString());
            float w = Screen.width / Mathf.Max(1.3f, Screen.height / 600f) - 24f;
            float h = _style.CalcHeight(content, w);
            var box = new Rect(8f, 8f, w + 8f, h + 12f);
            { Color __c = GUI.color; GUI.color = new Color(0.055f, 0.075f, 0.125f, 1f); GUI.DrawTexture(box, Texture2D.whiteTexture); GUI.color = __c; }   // 11/27: 배경 불투명 (뒤 화면이 비쳐 글자가 안 읽혔다)
            GUI.Label(new Rect(12f, 14f, w, h), content, _style);
        }
    }
}
