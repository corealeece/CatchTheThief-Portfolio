using System;
using System.Diagnostics;

namespace CTT.Voice
{
    /// <summary>
    /// 봇의 "귀" — 받은 무전을 화자(슬롯)별로 한 발화 단위로 모아 넘긴다 (BOT-206 ASR 입력).
    /// 재생(PlaybackScheduler)을 쓰지 않는 헤드리스 봇에서만 쓴다: 이때 JitterBuffer 의 소비자는 메인 스레드 하나뿐.
    ///
    /// ▸ 시작: 시작 플래그 패킷 (유실되면 첫 패킷)
    /// ▸ 끝:   종료 플래그 패킷 (PTT 를 뗀 순간) — 없으면 마지막 패킷 후 0.8초
    /// ▸ seq 간격으로 무음 구간을 복원해서 원래 길이 그대로 만든다
    /// 결과는 16kHz mono float — faster-whisper 입력 형식 그대로. 가까이(대면) 말인지도 같이 넘긴다 (발화 첫 패킷의 FlagProximity).
    /// </summary>
    public sealed class UtteranceCollector
    {
        const int MaxSeconds = 10;

        readonly JitterBuffer _jb;
        readonly int _fs;
        readonly int _maxFrames;
        readonly float[] _tmp;
        readonly Slot[] _slots = new Slot[JitterBuffer.MaxSpeakers];
        readonly long _timeoutTicks = (long)(0.8 * Stopwatch.Frequency);

        public int MinFrames = 15; // 0.3초 미만은 버린다 (PTT 탭 등)

        /// <summary>
        /// 11/30: 가까이 말은 송신이 닫힐 때까지 기다리지 않고, 말소리가 작아진 채 약 0.4초가 지나면 그때까지를 먼저 넘긴다 (EarCutter).
        /// 예전엔 송신이 끝나거나 10초가 차야 넘겼다 — 주변이 시끄러우면 송신이 안 끝나서, 다른 PC 사람이 봇한테 한 말이 10초씩 늦게 들어갔다 (빌드 시험 로그에 10.0초짜리 덩어리가 줄줄이).
        /// 무전(V)은 그대로 버튼을 뗄 때 넘긴다
        /// </summary>
        public bool CutOnQuiet = true;
        const int PreFrames = 12;   // 끊은 뒤 다시 말할 때 앞에 붙여 줄 직전 소리 (0.24초 — 말 첫머리)

        sealed class Slot
        {
            public float[] buf;
            public bool active, everEnded, proximity;
            public uint baseSeq, lastEndSeq;
            public int maxRel = -1, endRel = -1;
            public long lastArrival;
            public readonly EarCutter cut = new EarCutter();
            public bool cutWait;        // 송신 도중에 끊어 넘김 → 다시 말소리가 날 때까지 기다리는 중
            public float[] pre;         // 기다리는 동안의 직전 소리 (고리)
            public readonly uint[] preSeq = new uint[PreFrames];
            public int preN;
        }

        public UtteranceCollector(JitterBuffer jb, int frameSamples, int sampleRate)
        {
            _jb = jb;
            _fs = frameSamples;
            _maxFrames = MaxSeconds * sampleRate / frameSamples;
            _tmp = new float[frameSamples];
            for (int i = 0; i < _slots.Length; i++) _slots[i] = new Slot { buf = new float[_maxFrames * frameSamples], pre = new float[PreFrames * frameSamples] };
        }

        /// <summary>메인 스레드에서 매 프레임. 발화가 끝나면 emit(slot, pcm16k, 가까이 말인가)</summary>
        public void Poll(int mySlot, Action<int, float[], bool> emit)
        {
            long now = Stopwatch.GetTimestamp();
            for (int s = 0; s < _slots.Length; s++)
            {
                var st = _slots[s];
                var ring = _jb.Speaker(s);
                while (ring.TryRead(_tmp, out uint seq, out byte flags, out _, out long arrival))
                {
                    if (s == mySlot) continue; // 내 목소리(에코)는 듣지 않는다
                    bool isStart = (flags & VoicePacket.FlagStart) != 0;
                    bool isEnd = (flags & VoicePacket.FlagEnd) != 0;

                    // 11/30: 송신 도중에 끊어 넘긴 뒤 — 다시 말소리가 날 때까지는 새 덩어리를 시작하지 않는다 (주변 소리만으로 덩어리를 만들지 않게)
                    if (st.cutWait)
                    {
                        if (isStart) st.cutWait = false;                 // 새 송신 → 아래에서 평소대로 시작
                        else if (isEnd) { st.cutWait = false; continue; }
                        else
                        {
                            if ((int)(seq - st.lastEndSeq) <= 0) continue;   // 이미 넘긴 덩어리의 낙오 패킷
                            bool loud = st.cut.Push(EarCutter.Rms(_tmp, _fs));
                            int pi = st.preN % PreFrames;
                            Array.Copy(_tmp, 0, st.pre, pi * _fs, _fs);
                            st.preSeq[pi] = seq;
                            st.preN++;
                            if (!loud) continue;
                            // 다시 말하기 시작 → 직전 소리를 앞에 붙여 새 덩어리
                            Array.Clear(st.buf, 0, st.buf.Length);
                            st.active = true;
                            st.cutWait = false;
                            st.baseSeq = seq - (uint)(PreFrames - 1);
                            st.maxRel = -1;
                            st.endRel = -1;
                            st.cut.Begin();
                            for (int k = 0; k < Math.Min(st.preN, PreFrames); k++)
                            {
                                int r = (int)(st.preSeq[k] - st.baseSeq);
                                if (r < 0 || r >= PreFrames) continue;
                                Array.Copy(st.pre, k * _fs, st.buf, r * _fs, _fs);
                                if (r > st.maxRel) st.maxRel = r;
                            }
                            st.preN = 0;
                            st.lastArrival = arrival;
                            continue;
                        }
                    }

                    if (isStart || !st.active)
                    {
                        if (!isStart && st.everEnded && (int)(seq - st.lastEndSeq) <= 0) continue; // 끝난 발화의 낙오 패킷
                        if (st.active) Flush(s, emit); // 끝 패킷 없이 새 발화 → 이전 것 마무리
                        Array.Clear(st.buf, 0, st.buf.Length);
                        st.active = true;
                        st.proximity = (flags & VoicePacket.FlagProximity) != 0;
                        st.baseSeq = seq;
                        st.maxRel = -1;
                        st.endRel = -1;
                        st.cut.Begin();
                    }

                    int rel = (int)(seq - st.baseSeq);
                    if (rel < 0) continue;
                    if (rel >= _maxFrames)
                    {
                        if (!(CutOnQuiet && st.proximity)) continue;
                        // 11/30: 가까이 말이 10초를 넘김 → 여기까지 넘기고 바로 이어서 새 덩어리 (예전엔 0.8초 기다렸다 넘겨서 그 사이 말이 빠졌다)
                        Flush(s, emit);
                        Array.Clear(st.buf, 0, st.buf.Length);
                        st.active = true;
                        st.baseSeq = seq;
                        st.maxRel = -1;
                        st.endRel = -1;
                        st.cut.Begin();
                        rel = 0;
                    }
                    st.lastArrival = arrival;

                    if (isEnd) { st.endRel = rel; continue; } // 끝 패킷은 무음 프레임
                    Array.Copy(_tmp, 0, st.buf, rel * _fs, _fs);
                    if (rel > st.maxRel) st.maxRel = rel;

                    if (CutOnQuiet && st.proximity)
                    {
                        st.cut.Push(EarCutter.Rms(_tmp, _fs));
                        if (st.cut.ShouldCut) { Flush(s, emit); st.cutWait = true; st.preN = 0; }
                    }
                }

                if (!st.active) continue;
                bool ended = st.endRel >= 0 && st.maxRel < st.endRel;             // 끝 패킷까지 도착
                bool timedOut = now - st.lastArrival > _timeoutTicks;              // 끝 패킷 유실 대비
                if (ended || timedOut) Flush(s, emit);
            }
        }

        void Flush(int s, Action<int, float[], bool> emit)
        {
            var st = _slots[s];
            st.active = false;
            st.everEnded = true;
            st.lastEndSeq = st.baseSeq + (uint)Math.Max(st.maxRel, st.endRel);
            int frames = st.maxRel + 1;
            if (frames < MinFrames) return;
            var pcm = new float[frames * _fs];
            Array.Copy(st.buf, pcm, pcm.Length);
            emit?.Invoke(s, pcm, st.proximity);
        }
    }
}
