using System;

namespace CTT.Voice
{
    /// <summary>
    /// 11/28: 원음(변조 전)에서 "지금 말하는 중인가"를 프레임마다 판단한다 — 가까이 말 송신 열기·유지, 말 사이 게이트, 봇 귀에 넘기기에 같이 쓴다.
    ///
    /// 예전 판단(VoiceSystem 안에 있던 것): 바닥 잡음보다 10dB 크고 + 음높이 자기상관 0.6 이상.
    ///   → 주변 잡음이 있으면 말소리가 10dB 를 못 넘거나 자기상관이 0.6 아래로 떨어져서 목소리가 아예 안 나가거나 말 도중에 끊겼다.
    ///   (흰 잡음 기준 신호대잡음비 약 5dB 아래면 자기상관이 0.6 을 못 넘는다)
    /// 지금:
    ///   · 음높이는 80~1000Hz 만 남겨서 찾는다 — 팬·에어컨 웅웅거림, 바람·키보드의 높은 잡음은 걸러져 목소리 쪽이 뚜렷해진다
    ///   · 열 때: 바닥 잡음 +6dB, 자기상관 0.5 / 말하는 중(유지): +4dB, 자기상관 0.4 — 한 번 말을 시작하면 더 너그럽게 (디스코드처럼 말 도중엔 안 끊김)
    ///   · 말하는 중에는 음높이가 없어도 바닥 잡음 +10dB 면 말로 본다 (ㅅ·ㅊ·ㅎ 같은 센 자음, 소리치기)
    ///   · 숨소리처럼 음높이 없는 소리로는 새로 열지 않는다 (예전과 같음). 쉬다가 열 때는 '열 때' 기준을 2프레임(40ms) 연속 넘어야 한다
    ///   · '유지' 기준만으로는 1.5초까지만 이어 간다 (팬·전원 웅웅 소리에 송신이 계속 열려 있지 않게)
    ///   실험(실제 TTS 말 16초 + 잡음, 말 프레임 중 나간 비율): 흰 잡음 5/0dB 예전 44/14% → 99/99% (-5dB 도 99%), 팬 5/0dB 51/19% → 99/100%, 전원 웅웅 5/0dB 35/9% → 99/99%.
    ///   말 도중 끊김 0번, 잡음만 있을 때 열림 0%
    ///   · 바닥 잡음은 말하는 동안 천천히만 올라간다 — 길게 말할 때 기준이 따라 올라가 뒷부분이 잘리던 것 방지
    /// 메인 스레드, 할당 없음.
    /// </summary>
    public sealed class SpeechDetector
    {
        public float OpenDb = 6f, KeepDb = 4f, LoudDb = 10f;
        public float OpenCorr = 0.5f, KeepCorr = 0.4f;
        /// <summary>음높이를 80~1000Hz 만 보고 찾는다</summary>
        public bool BandLimit = true;
        /// <summary>끄면 음높이 없이 크기만 본다 (열기 = LoudDb, 유지 = KeepDb)</summary>
        public bool NeedsVoice = true;
        /// <summary>말하는 동안 바닥 잡음을 천천히만 올린다</summary>
        public bool SlowFloorWhileSpeaking = true;
        public float MinRms = 0.004f;
        /// <summary>유지 기준(너그러운 쪽)만으로 이어 갈 수 있는 최대 시간 (ms). 이 안에 '열 때' 기준을 넘는 소리가 다시 없으면 말이 끝난 것으로 본다
        /// — 웅웅거리는 팬·전원 잡음처럼 음높이가 있어 보이는 잡음에 송신이 계속 열려 있지 않게</summary>
        public int KeepMaxMs = 1500;
        /// <summary>쉬는 동안 바닥 잡음이 올라가는 빠르기 (프레임당). 내려갈 땐 0.05 로 빨리</summary>
        public float FloorUpRate = 0.002f;
        /// <summary>쉬다가 새로 열 때 '열 때' 기준을 연속으로 넘어야 하는 프레임 수 (잡음이 잠깐 튀는 것에 안 열리게)</summary>
        public int OpenFrames = 2;   // 11/28 실험: 1 이면 웅웅거리는 팬 잡음(0dB)에 혼자 열림 75%, 2 면 0% (말 감지는 그대로 96~100%)
        int _strongRun;

        public float Floor { get; private set; } = 0.003f;
        public float LastRms { get; private set; }
        public float LastCorr { get { return _pitch.LastCorr; } }

        readonly PitchTracker _pitch;
        readonly Biquad _hp, _lp, _hp2;
        readonly float[] _buf;
        readonly int _sr;
        int _sinceStrongMs = 1 << 20;

        public SpeechDetector(int sampleRate, int maxFrame = 1024)
        {
            _sr = sampleRate;
            _pitch = new PitchTracker(sampleRate, 150, 0.3f);
            _hp = Biquad.HighPass(sampleRate, 80f);
            _hp2 = Biquad.HighPass(sampleRate, 80f);
            _lp = Biquad.LowPass(sampleRate, 1000f);
            _buf = new float[maxFrame];
        }

        float Thr(float db) { return Math.Max(MinRms, Floor * (float)Math.Pow(10.0, db / 20.0)); }

        /// <param name="speaking">지금 말하는 중으로 보고 있나 (송신 중이거나 게이트가 열려 있음) → 유지 기준(더 너그럽게)</param>
        /// <param name="trackFloor">바닥 잡음을 갱신할지 (마이크를 잠시 끈 동안은 false)</param>
        /// <returns>이 프레임이 말소리인가</returns>
        public bool Push(float[] frame, int n, bool speaking, bool trackFloor = true)
        {
            double s = 0;
            for (int i = 0; i < n; i++) s += frame[i] * frame[i];
            float rms = n > 0 ? (float)Math.Sqrt(s / n) : 0f;
            LastRms = rms;
            if (trackFloor)
                Floor += (rms - Floor) * (rms < Floor ? 0.05f : (speaking && SlowFloorWhileSpeaking ? 0.0005f : FloorUpRate));

            if (!NeedsVoice) return rms >= Thr(speaking ? KeepDb : LoudDb);

            if (BandLimit && n <= _buf.Length)
            {
                for (int i = 0; i < n; i++) _buf[i] = _lp.Process(_hp2.Process(_hp.Process(frame[i])));
                _pitch.Push(_buf, n);
            }
            else _pitch.Push(frame, n);

            float corr = _pitch.LastCorr;
            bool strong = rms >= Thr(OpenDb) && corr >= OpenCorr;
            int frameMs = n * 1000 / Math.Max(1, _sr);
            _sinceStrongMs = strong ? 0 : Math.Min(1 << 20, _sinceStrongMs + frameMs);
            _strongRun = strong ? _strongRun + 1 : 0;
            if (strong && (speaking || _strongRun >= OpenFrames)) return true;
            if (!speaking || _sinceStrongMs > KeepMaxMs) return false;
            return (rms >= Thr(KeepDb) && corr >= KeepCorr) || rms >= Thr(LoudDb);
        }
    }
}
