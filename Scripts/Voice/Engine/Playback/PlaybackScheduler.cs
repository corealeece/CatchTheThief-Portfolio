using System;
using System.Diagnostics;

namespace CTT.Voice
{
    /// <summary>
    /// 시간 기준 재생 (VOI-403, 405) — 오디오 스레드 전용.
    ///
    /// ▸ 재생 시작 판정은 "버퍼 적재량"이 아니라 "발화 첫 프레임 도착 후 경과 시간 ≥ 960ms"
    ///   (networkJitterMs 60 + radioRelayMs 900). 적재량 기준이면 네트워크 상태에 따라 시작 시점이 흔들려
    ///   지연이 일정하지 않고, 그러면 AI 은폐 효과도 흔들린다.
    /// ▸ 이후 각 프레임은 seq(마이크 프레임 카운터)로 재생 시각이 정해진다: 시작 + (seq - 첫 seq) × 20ms.
    ///   → 순서가 뒤바뀐 패킷은 제자리에 끼워지고, 송신하지 않은 무음 구간·유실 구간은 침묵으로 복원된다 (VOI-208).
    /// ▸ 이 규칙은 모든 화자에게 동일하다. 봇의 합성음이 섞여도 지연 차이가 생기지 않는다 (VOI-407).
    /// ▸ 이 클래스 안에서는 메모리 할당·락·로그·Unity API 호출을 하지 않는다 (VOI-405).
    /// ▸ 대면(가까이) 말 (11/14): 발화 첫 패킷의 FlagProximity 로 정한다. 무전 지연 없이(네트워크 지터만), 무전 효과·스퀠치 없이,
    ///   SetMix 로 받은 거리 크기·좌우 방향으로 원음을 섞는다. 무전은 지금처럼 지지직 + 같은 편만 (radioDirect 면 가까이서 원음으로).
    /// </summary>
    public sealed class PlaybackScheduler
    {
        const int Window = 128; // 화자별 재정렬 창: 128 프레임 = 2.56초
        // 11/27 끊김 줄이기: 온라인에서는 호스트·참가자 화면이 잠깐 버벅이거나 Steam 릴레이가 흔들리면 패킷이 여유(120ms)보다 늦게 와서
        //   그 부분을 버렸다 → 말 중간이 뚝 끊기고 그 음절은 안 들렸다.
        //   이제는 '다음에 올 차례인 패킷'이 늦게 오면 버리지 않고 재생 위치를 그만큼 뒤로 민다 → 잠깐 멈췄다가 내용은 다 들린다.
        //   늦었던 만큼 그 사람의 다음 말부터 여유를 늘리고(최대 240ms), 말이 끝날 때마다 조금씩 줄인다.
        const int MaxCatchUpFrames = 30;    // 한 번에 늦춰 줄 수 있는 최대 (600ms = 말 끝 판정 시간) — 더 늦으면 예전처럼 버린다
        const int MaxShiftFramesPerUtt = 40; // 한 발화에서 늦출 수 있는 합계 (800ms) — 지연이 끝없이 쌓이지 않게
        const int MaxExtraMs = 240;
        /// <summary>끄면 예전처럼 늦은 패킷을 버린다 (비교 시험용)</summary>
        public static bool CatchUp = true;

        readonly JitterBuffer _jb;
        readonly VoiceMetrics _metrics;
        readonly int _outRate, _fs, _frameMs;
        readonly double _srcPerOut;
        readonly long _delayTicks, _proxDelayTicks, _endTimeoutTicks;
        readonly float _volume;
        readonly VoiceConfig _cfg;
        readonly Speaker[] _sp;
        readonly float[] _tmp;
        readonly SincKernel _interp; // 16k→출력 레이트 고품질 보간 (null = 예전 선형 보간)
        long _clock; // 누적 출력 샘플 수 (오디오 장치 시계)

        /// <summary>(slot, 첫 seq, 재생 시작 Stopwatch 틱) — 왕복 지연 측정용 (NFR-804)</summary>
        public readonly EventRing PlayStarts = new EventRing(64);
        public int DelayMs { get; }

        sealed class Speaker
        {
            public readonly float[][] win = new float[Window][];
            public readonly uint[] winSeq = new uint[Window];
            public readonly bool[] has = new bool[Window];
            public bool active, started, endSeen, everEnded, hasTx;
            public volatile bool proximity;          // 이번 발화가 가까이 말인가 (아니면 무전)
            public float curL = 1f, curR = 1f, curRad = 1f; // 지금 섞는 크기 (블록마다 목표로 부드럽게)
            public uint baseSeq, endRel, maxRel, lastUttEndSeq;
            public long startSample, lastArrival, clearedRel;
            public ushort lastTx;
            public int extraMs, shiftedFrames;   // 11/27: 이 사람에게 더 주는 여유(배운 값) / 이번 발화에서 늦춘 합계
            public RadioToneFilter filter;
            public ProceduralSquelch squelch;
            public volatile bool speaking;
            public volatile int bufferedMs;
        }

        public PlaybackScheduler(JitterBuffer jb, VoiceMetrics metrics, VoiceConfig c, int outRate)
        {
            _jb = jb;
            _metrics = metrics;
            _outRate = outRate;
            _fs = c.FrameSamples;
            _frameMs = c.frameMs;
            _srcPerOut = (double)c.sampleRate / outRate;
            DelayMs = c.TotalDelayMs;
            _delayTicks = (long)(c.TotalDelayMs / 1000.0 * Stopwatch.Frequency);
            _proxDelayTicks = (long)(c.networkJitterMs / 1000.0 * Stopwatch.Frequency);   // 가까이 말은 무전 중계 지연 없음
            _endTimeoutTicks = (long)(0.6 * Stopwatch.Frequency);
            _volume = c.voiceVolume;
            _cfg = c;
            _tmp = new float[_fs];
            // 선형 보간은 3~7kHz 목소리의 '거울상'을 13~21kHz 에 −5~−22dB 로 남겨 쇳소리·쉬익이 됐다 → 윈도 sinc (6.8kHz 통과, 8.4kHz 부터 −70dB)
            if (c.hqResample && outRate != c.sampleRate)
                _interp = new SincKernel(2.0 * 0.475 * c.sampleRate / c.sampleRate, SincKernel.HalfFor(70, 0.1 * c.sampleRate, c.sampleRate), SincKernel.BetaFor(70));

            _sp = new Speaker[JitterBuffer.MaxSpeakers];
            for (int s = 0; s < _sp.Length; s++)
            {
                var sp = new Speaker();
                for (int w = 0; w < Window; w++) sp.win[w] = new float[_fs];
                sp.filter = new RadioToneFilter(c, outRate, 0x9E3779B9u * (uint)(s + 1));
                sp.squelch = new ProceduralSquelch(outRate, c.squelchOpenMs, c.squelchCloseMs, c.squelchLevel, 0x85EBCA6Bu * (uint)(s + 1));
                _sp[s] = sp;
            }
        }

        // ── 화자별 섞는 크기 (메인 스레드에서 바꾸고 오디오 스레드는 읽기만) ──
        const int MixSlots = 16;
        readonly float[] _near = Fill(MixSlots, 1f);     // 가까이 말 크기 (거리) 0~1
        readonly float[] _pan = new float[MixSlots];     // -1 왼쪽 ~ +1 오른쪽
        readonly float[] _radio = Fill(MixSlots, 1f);    // 무전 크기 (0 = 상대 편 무전이라 안 들림)
        readonly bool[] _radioDirect = new bool[MixSlots]; // 무전인데 바로 옆이라 원음으로 들림
        /// <summary>반대쪽 귀를 얼마나 줄일지 (0 = 방향 없음, 1 = 완전히 한쪽)</summary>
        public float PanDepth = 0.6f;
        long _lastAudibleTicks;
        static float[] Fill(int n, float v) { var a = new float[n]; for (int i = 0; i < n; i++) a[i] = v; return a; }

        /// <summary>이 화자의 무전 소리를 내지 않는다 (타이밍·버퍼는 그대로 진행)</summary>
        public void SetMuted(int slot, bool muted) { if (slot >= 0 && slot < MixSlots) _radio[slot] = muted ? 0f : 1f; }
        /// <summary>near = 가까이 말 크기(거리), pan = 좌우(-1~1), radio = 무전 크기, radioDirect = 무전을 무전기 소리 대신 옆 사람 목소리로</summary>
        public void SetMix(int slot, float near, float pan, float radio, bool radioDirect)
        {
            if (slot < 0 || slot >= MixSlots) return;
            _near[slot] = near < 0f ? 0f : (near > 1f ? 1f : near);
            _pan[slot] = pan < -1f ? -1f : (pan > 1f ? 1f : pan);
            _radio[slot] = radio < 0f ? 0f : (radio > 1f ? 1f : radio);
            _radioDirect[slot] = radioDirect;
        }
        /// <summary>지금(또는 마지막) 발화가 가까이 말인가</summary>
        public bool IsProximity(int slot) => slot >= 0 && slot < _sp.Length && _sp[slot].proximity;
        /// <summary>최근 sec 초 안에 스피커로 누군가의 목소리가 나갔는가 — 스피커 소리가 마이크로 다시 들어가는 것 막기용</summary>
        public bool RecentlyAudible(double sec) => Stopwatch.GetTimestamp() - System.Threading.Interlocked.Read(ref _lastAudibleTicks) < (long)(sec * Stopwatch.Frequency);
        /// <summary>11/28: 최근(약 0.3초) 스피커로 내보낸 목소리 크기 (RMS, 가장 큰 값 유지). 마이크가 스피커 소리를 듣는지(헤드셋인지) 재는 데 쓴다</summary>
        public float RecentOutputLevel => Stopwatch.GetTimestamp() - System.Threading.Interlocked.Read(ref _peakTicks) > Stopwatch.Frequency * 6 / 10 ? 0f : _peakLevel;
        volatile float _peakLevel;
        long _peakTicks;

        public bool IsSpeaking(int slot) => slot >= 0 && slot < _sp.Length && _sp[slot].speaking;
        public int BufferedMs(int slot) => slot >= 0 && slot < _sp.Length ? _sp[slot].bufferedMs : 0;
        public int MaxBufferedMs()
        {
            int m = 0;
            for (int i = 0; i < _sp.Length; i++) if (_sp[i].bufferedMs > m) m = _sp[i].bufferedMs;
            return m;
        }

        /// <summary>OnAudioFilterRead 에서 호출</summary>
        public void Render(float[] data, int channels)
        {
            int frames = data.Length / channels;
            long cb = _clock;
            long now = Stopwatch.GetTimestamp();
            Array.Clear(data, 0, data.Length);

            for (int s = 0; s < _sp.Length; s++)
            {
                Drain(s, cb, now);
                RenderSpeaker(s, data, channels, frames, cb, now);
            }
            double sq = 0;
            for (int i = 0; i < data.Length; i++)
            {
                float v = data[i];
                sq += v * v;
                data[i] = v > 1f ? 1f : (v < -1f ? -1f : v);
            }
            float lv = data.Length > 0 ? (float)Math.Sqrt(sq / data.Length) : 0f;
            if (lv >= _peakLevel || now - System.Threading.Interlocked.Read(ref _peakTicks) > Stopwatch.Frequency * 3 / 10)
            {
                _peakLevel = lv;
                System.Threading.Interlocked.Exchange(ref _peakTicks, now);
            }
            _clock += frames;
        }

        long PlayingRel(Speaker sp, long at) =>
            at <= sp.startSample ? 0 : (long)((at - sp.startSample) * _srcPerOut) / _fs;

        void Drain(int s, long cb, long now)
        {
            var sp = _sp[s];
            var ring = _jb.Speaker(s);
            while (ring.TryRead(_tmp, out uint seq, out byte flags, out ushort tx, out long arrival))
            {
                bool isStart = (flags & VoicePacket.FlagStart) != 0;

                // 유실 / 순서 뒤바뀜 계측 (송신 패킷 카운터)
                if (isStart) sp.hasTx = false;
                if (sp.hasTx)
                {
                    int d = (short)(ushort)(tx - sp.lastTx);
                    if (d > 1) _metrics.AddLost(d - 1);
                    else if (d <= 0) _metrics.AddReordered();
                    if (d > 0) sp.lastTx = tx;
                }
                else { sp.hasTx = true; sp.lastTx = tx; }

                if (isStart)
                {
                    if (sp.active && seq == sp.baseSeq) continue; // 중복
                    Begin(sp, seq, arrival, cb, now, (flags & VoicePacket.FlagProximity) != 0);
                }
                else if (!sp.active)
                {
                    // 이미 끝난 발화의 낙오 패킷은 버린다
                    if (sp.everEnded && (int)(seq - sp.lastUttEndSeq) <= 0) { _metrics.AddLate(); continue; }
                    Begin(sp, seq, arrival, cb, now, (flags & VoicePacket.FlagProximity) != 0); // 시작 패킷이 유실됨 → 이 패킷 기준으로 시작
                }

                long rel = (int)(seq - sp.baseSeq);
                long playing = sp.started ? PlayingRel(sp, cb) : 0;
                if (CatchUp && rel >= 0 && rel < playing && sp.started && rel == (long)sp.maxRel + 1)
                {
                    // 다음 차례 패킷이 늦게 왔다 (그 사이는 아직 아무것도 안 와서 침묵이 나갔다) → 버리지 않고 재생 위치를 그만큼 뒤로
                    long behind = playing - rel + 1;
                    if (behind <= MaxCatchUpFrames && sp.shiftedFrames + behind <= MaxShiftFramesPerUtt)
                    {
                        sp.startSample += (long)(behind * _fs / _srcPerOut);
                        sp.shiftedFrames += (int)behind;
                        int lateMs = (int)behind * _frameMs;
                        if (lateMs + 20 > sp.extraMs) sp.extraMs = Math.Min(MaxExtraMs, lateMs + 20);
                        _metrics.AddCatchUp(lateMs);
                        playing = PlayingRel(sp, cb);
                    }
                }
                if (rel < 0 || rel < playing) { _metrics.AddLate(); continue; }        // 이미 지나간 자리
                if (rel >= playing + Window - 2) { _metrics.OnRingOverrun(); continue; } // 창 밖

                int idx = (int)(seq % Window);
                Array.Copy(_tmp, sp.win[idx], _fs);
                sp.winSeq[idx] = seq;
                sp.has[idx] = true;
                if ((uint)rel > sp.maxRel) sp.maxRel = (uint)rel;
                if ((flags & VoicePacket.FlagEnd) != 0) { sp.endSeen = true; sp.endRel = (uint)rel; }
                sp.lastArrival = arrival;
            }
        }

        void Begin(Speaker sp, uint seq, long arrival, long cb, long now, bool proximity)
        {
            if (sp.active) Array.Clear(sp.has, 0, Window);
            sp.proximity = proximity;
            sp.active = true;
            sp.started = false;
            sp.endSeen = false;
            sp.baseSeq = seq;
            sp.maxRel = 0;
            sp.clearedRel = 0;
            sp.lastArrival = arrival;
            sp.shiftedFrames = 0;
            long extra = (long)(sp.extraMs / 1000.0 * Stopwatch.Frequency);   // 11/27: 이 사람 패킷이 늦게 오던 만큼 여유를 더 준다
            long due = arrival + (proximity ? _proxDelayTicks : _delayTicks) + extra - now;   // 도착 시각 + 지연(무전 960ms 또는 설정값 / 가까이 = 지터만)
            long off = due > 0 ? due * _outRate / Stopwatch.Frequency : 0;
            sp.startSample = cb + off;
        }

        void End(Speaker sp)
        {
            sp.active = false;
            sp.speaking = false;
            sp.everEnded = true;
            sp.lastUttEndSeq = sp.baseSeq + Math.Max(sp.maxRel, sp.endSeen ? sp.endRel : 0u);
            if (!sp.proximity) sp.squelch.Close();   // 가까이 말은 무전기가 아니라 '칙' 소리 없음
            if (sp.shiftedFrames == 0) sp.extraMs = sp.extraMs * 4 / 5;   // 이번 말은 늦지 않았다 → 여유를 조금씩 되돌린다
            Array.Clear(sp.has, 0, Window);
            sp.bufferedMs = 0;
        }

        /// <summary>윈도 sinc 보간: ip+t 위치 (16kHz 도메인). ok = ip 샘플이 도착해 있는가</summary>
        float Interp(Speaker sp, long ip, float t, out bool ok)
        {
            int H = _interp.Half;
            float acc = 0f;
            ok = false;
            for (int k = -H + 1; k <= H; k++)
            {
                long q = ip + k;
                if (q < 0) continue;
                float v = SampleAt(sp, q, out bool o2);
                if (k == 0) ok = o2;
                acc += v * _interp.At(t - k);
            }
            return acc;
        }

        float SampleAt(Speaker sp, long abs, out bool ok)
        {
            if (abs < 0) { ok = false; return 0f; }
            long rel = abs / _fs;
            uint seq = sp.baseSeq + (uint)rel;
            int idx = (int)(seq % Window);
            if (sp.has[idx] && sp.winSeq[idx] == seq) { ok = true; return sp.win[idx][abs - rel * _fs]; }
            ok = false;
            return 0f;
        }

        void RenderSpeaker(int s, float[] data, int ch, int frames, long cb, long now)
        {
            var sp = _sp[s];
            if (!sp.active && !sp.squelch.Busy) return;

            // 섞는 크기: 가까이 말(또는 바로 옆에서 들리는 무전) = 거리·방향 크기로 원음 / 무전 = 지지직 섞어서 무전 크기로
            bool direct = sp.proximity || (s < MixSlots && _radioDirect[s]);
            float tL = 0f, tR = 0f, tRad = 0f;
            if (direct)
            {
                float near = s < MixSlots ? _near[s] : 1f, pan = s < MixSlots ? _pan[s] : 0f;
                tL = near * (pan > 0f ? 1f - pan * PanDepth : 1f);
                tR = near * (pan < 0f ? 1f + pan * PanDepth : 1f);
            }
            else tRad = s < MixSlots ? _radio[s] : 1f;
            float l0 = sp.curL, r0 = sp.curR, d0 = sp.curRad, inv = frames > 0 ? 1f / frames : 1f;
            bool audible = false;

            int starved = 0;
            for (int i = 0; i < frames; i++)
            {
                long o = cb + i;
                float voice = 0f;
                bool open = false;

                if (sp.active && o >= sp.startSample)
                {
                    if (!sp.started)
                    {
                        sp.started = true;
                        sp.speaking = true;
                        if (!sp.proximity) sp.squelch.Open();
                        PlayStarts.TryWrite(s, sp.baseSeq, now + (o - cb) * Stopwatch.Frequency / _outRate);
                    }

                    double p = (o - sp.startSample) * _srcPerOut; // 16kHz 도메인 위치
                    long ip = (long)p;
                    float t = (float)(p - ip);
                    long rel = ip / _fs;

                    bool finished = sp.endSeen
                        ? rel > sp.endRel
                        : rel > sp.maxRel && now - sp.lastArrival > _endTimeoutTicks; // 끝 패킷 유실 대비
                    if (finished) End(sp);
                    else
                    {
                        bool ok;
                        if (_interp != null) voice = Interp(sp, ip, t, out ok);
                        else
                        {
                            float a = SampleAt(sp, ip, out ok);
                            float b = SampleAt(sp, ip + 1, out _);
                            voice = a + (b - a) * t;
                        }
                        open = true;
                        if (!ok && rel > sp.maxRel) starved++; // 아직 도착하지 않은 구간 = 언더런
                    }
                }

                float sq = sp.squelch.Next();
                if (!open && sq == 0f && !sp.squelch.Busy) continue;

                // 블록 안에서 크기를 부드럽게 바꾼다 (걸어가며 거리가 바뀌어도 '톡' 소리 없게)
                float ramp = (i + 1) * inv;
                float gl = l0 + (tL - l0) * ramp, gr = r0 + (tR - r0) * ramp, gd = d0 + (tRad - d0) * ramp;
                // radioEffect 꺼짐 = 무전 필터·잡음·스퀠치 없이 원음 그대로. 크기 0(상대 편 무전)이면 필터도 안 돌린다
                float rad = gd > 0.0001f ? (_cfg.radioEffect ? sp.filter.Process(voice, sq, open) : voice) * gd : 0f;
                float yl = (voice * gl + rad) * _volume, yr = (voice * gr + rad) * _volume;
                if (open && gl + gr + gd > 0.02f) audible = true;
                int k = i * ch;
                if (ch == 1) data[k] += 0.5f * (yl + yr);
                else
                {
                    data[k] += yl; data[k + 1] += yr;
                    float mid = 0.5f * (yl + yr);
                    for (int c = 2; c < ch; c++) data[k + c] += mid;
                }
            }
            sp.curL = tL; sp.curR = tR; sp.curRad = tRad;
            if (audible) System.Threading.Interlocked.Exchange(ref _lastAudibleTicks, now);

            if (starved > 0) _metrics.AddUnderrunSamples(starved);

            if (sp.active)
            {
                long cur = sp.started ? PlayingRel(sp, cb + frames) : 0;
                while (sp.clearedRel + 1 < cur) // 재생이 끝난 칸 비우기
                {
                    uint sq2 = sp.baseSeq + (uint)sp.clearedRel;
                    int idx = (int)(sq2 % Window);
                    if (sp.winSeq[idx] == sq2) sp.has[idx] = false;
                    sp.clearedRel++;
                }
                long ahead = (long)sp.maxRel + 1 - cur;
                sp.bufferedMs = ahead > 0 ? (int)(ahead * _frameMs) : 0;
            }
        }
    }
}
