using System;
using CTT.Voice;
using UnityEngine;

namespace CTT.Bot.Speech
{
    /// <summary>
    /// 봇 음성을 사람과 동일한 슬롯·동일한 648 byte 규격으로 무전 채널에 주입한다 (BOT-210, BOT-217).
    /// Bot 이 음성에 영향을 줄 수 있는 유일한 경로다 (설계 1.1.2 ② 공통 음성 경로).
    ///
    /// ▸ 봇도 VoiceSystem.BeginTransmit 을 거친다 → 같은 VoiceChannelPolicy (쿨다운 15초·1회 8초) 적용
    /// ▸ 프레임은 실제 시간 20ms 마다 한 장씩만 내보낸다 → 사람 마이크와 같은 페이스, 같은 seq 규칙
    /// ▸ 이후 발화 감지·PCM16·패킷·릴레이·960ms 지연·무전 음색은 사람과 완전히 같은 코드를 탄다
    /// ▸ proximity = 가까이(대면) 말 (11/14): 무전 규칙 없이, 받는 쪽에서 거리·방향 크기로 — 사람이 V 없이 말하는 것과 같다
    /// </summary>
    [RequireComponent(typeof(VoiceSystem))]
    public class RadioInjector : MonoBehaviour, IVoiceFrameSource
    {
        public VoiceSystem voice;
        [Tooltip("합성음이 끝난 뒤 송신을 닫기 전 여유 (사람이 말을 마치고 V 키를 떼는 간격)")]
        public int tailMs = 200;

        public bool IsInjecting => _active;
        /// <summary>지금(또는 마지막) 송신이 가까이 말인가</summary>
        public bool LastProximity { get; private set; }
        public event Action<bool> InjectStateChanged;

        float[] _queue = new float[0];
        int _qRead, _qLen, _tailFrames;
        float[] _frame;
        uint _counter;
        double _nextFrameAt;
        bool _active;
        bool _open;            // true = 큐가 비어도 PTT 를 누른 채 다음 말을 기다린다
        double _openDeadline;
        Resampler _rs;

        /// <summary>BeginStream(keepOpen) 으로 열려 있고 아직 닫히지 않았는가</summary>
        public bool IsOpen => _active && _open;

        void Awake()
        {
            if (voice == null) voice = GetComponent<VoiceSystem>();
            voice.useMicrophone = false; // 봇 클라이언트는 마이크를 쓰지 않는다
        }

        void Start() => voice.SetFrameSource(this);

        /// <summary>
        /// 합성 음성을 무전에 올린다. 채널 규칙상 지금 송신할 수 없으면 false 와 사유를 돌려준다
        /// (호출 측은 사람처럼 기다리거나 퀵챗으로 먼저 응답한다 — BOT-211).
        /// </summary>
        /// <summary>
        /// 합성 음성을 무전에 올린다. 채널 규칙상 지금 송신할 수 없으면 false 와 사유를 돌려준다
        /// (호출 측은 사람처럼 기다리거나 퀵챗으로 먼저 응답한다 — BOT-211).
        /// </summary>
        public bool Inject(float[] pcm, int sampleRate, out DenyReason reason, out float remainSec, bool proximity = false)
            => BeginStream(pcm, sampleRate, false, 0f, out reason, out remainSec, proximity);

        /// <summary>
        /// 스트리밍 송신 시작. keepOpen 이면 보낼 음성이 떨어져도 PTT 를 누른 채 기다린다 —
        /// 사람이 버튼을 누르고 "어..." 한 뒤 생각하고 말을 잇는 것과 같다. Append 로 이어 붙이고,
        /// maxWaitSec 안에 아무것도 안 오거나 CloseStream 이 불리면 닫힌다. 1회 8초 제한은 그대로 적용.
        /// </summary>
        public bool BeginStream(float[] firstPcm, int sampleRate, bool keepOpen, float maxWaitSec,
                                out DenyReason reason, out float remainSec, bool proximity = false)
        {
            reason = DenyReason.None; remainSec = 0;
            if (!voice.Initialized) { reason = DenyReason.NotInitialized; return false; }
            if (_active) { reason = DenyReason.Busy; return false; }
            if (!voice.BeginTransmit(proximity)) { reason = voice.LastDeny; remainSec = voice.LastDenyRemain; return false; }
            LastProximity = proximity;

            var cfg = voice.Config;
            _frame ??= new float[cfg.FrameSamples];
            _qRead = _qLen = 0;
            Enqueue(firstPcm, sampleRate);
            // 11/26: 꼬리 = 사람이 V 를 떼는 간격 + 보이스 체인저 지연 + 여유. 변조된 소리는 그만큼 늦게 나와서, 200ms 만 기다리면
            // 계산이 조금만 밀려도 말끝("멈출게")이 잘려 "어..."만 들렸다
            _tailFrames = Math.Max(1, (tailMs + voice.OutputLatencyMs + 120) / cfg.frameMs);
            _open = keepOpen;
            _openDeadline = VoiceSystem.Now + maxWaitSec;

            _nextFrameAt = VoiceSystem.Now;
            _active = true;
            InjectStateChanged?.Invoke(true);
            return true;
        }

        /// <summary>열려 있는 송신에 음성을 이어 붙인다. final 이면 다 보낸 뒤 송신을 닫는다.</summary>
        public bool Append(float[] pcm, int sampleRate, bool final = true)
        {
            if (!_active) return false; // 이미 닫힘 (대기 시간 초과 / 8초 제한)
            Enqueue(pcm, sampleRate);
            if (final) _open = false;
            return true;
        }

        /// <summary>더 보낼 말이 없다 — 남은 것만 보내고 닫는다.</summary>
        public void CloseStream() => _open = false;

        void Enqueue(float[] pcm, int sampleRate)
        {
            if (pcm == null || pcm.Length == 0) return;
            var cfg = voice.Config;
            if (_rs == null) _rs = new Resampler(sampleRate, cfg.sampleRate);
            else _rs.Rebuild(sampleRate, cfg.sampleRate);

            // 이미 보낸 앞부분은 버리고 앞으로 당긴다
            if (_qRead > 0)
            {
                Array.Copy(_queue, _qRead, _queue, 0, _qLen - _qRead);
                _qLen -= _qRead;
                _qRead = 0;
            }
            var src = (float[])pcm.Clone();
            var tmp = new float[_rs.MaxOutput(src.Length)];
            int n = _rs.Convert(src, src.Length, tmp);
            if (_queue.Length < _qLen + n) Array.Resize(ref _queue, _qLen + n);
            Array.Copy(tmp, 0, _queue, _qLen, n);
            _qLen += n;
        }

        /// <summary>VoiceSystem.Update 가 매 프레임 호출. 실제 경과 시간만큼만 프레임을 낸다.</summary>
        /// <summary>VoiceSystem.Update 가 매 프레임 호출. 실제 경과 시간만큼만 프레임을 낸다.</summary>
        public void Pump(VoiceFrameSink sink)
        {
            if (!_active) return;
            double now = VoiceSystem.Now;
            double step = voice.Config.frameMs / 1000.0;
            int fs = voice.Config.FrameSamples;

            while (_nextFrameAt <= now)
            {
                if (!voice.IsTransmitting) { Finish(false); return; } // 8초 제한 등으로 정책이 닫음

                int n = Math.Min(fs, _qLen - _qRead);
                if (n > 0) Array.Copy(_queue, _qRead, _frame, 0, n);
                if (n < fs) Array.Clear(_frame, Math.Max(0, n), fs - Math.Max(0, n));
                _qRead += Math.Max(0, n);

                _counter++;
                sink?.Invoke(_frame, _counter);
                _nextFrameAt += step;

                if (_qRead < _qLen) continue;
                if (_open && now < _openDeadline) continue; // 다음 말을 기다리는 중 — 무음으로 PTT 유지
                _open = false;
                if (--_tailFrames <= 0) { Finish(true); return; }
            }
        }

        void Finish(bool endTransmit)
        {
            _active = false;
            _open = false;
            _qLen = _qRead = 0;
            if (endTransmit) voice.EndTransmit();
            InjectStateChanged?.Invoke(false);
        }

        /// <summary>합성음을 20ms(320 샘플) 프레임으로 자른다. 마지막 프레임은 0 으로 채움.</summary>
        public static float[][] SplitTo20msFrames(float[] pcm16k, int frameSamples = VoicePacket.FrameSamples)
        {
            int count = (pcm16k.Length + frameSamples - 1) / frameSamples;
            var frames = new float[count][];
            for (int i = 0; i < count; i++)
            {
                frames[i] = new float[frameSamples];
                int n = Math.Min(frameSamples, pcm16k.Length - i * frameSamples);
                Array.Copy(pcm16k, i * frameSamples, frames[i], 0, n);
            }
            return frames;
        }
    }
}
