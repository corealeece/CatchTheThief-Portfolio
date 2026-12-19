using System;

namespace CTT.Voice
{
    /// <summary>
    /// 무전기 음색 (VOI-406, 407): HPF 300Hz → LPF 3kHz (각 2단, 24dB/oct) → 소프트 클립 → 잡음 베드.
    /// 전원(사람·봇)에게 똑같이 적용되므로 음질 차이가 봇 판별 단서가 되지 않는다.
    /// 샘플 단위 처리, 할당 없음 — 오디오 스레드 전용.
    /// </summary>
    public sealed class RadioToneFilter
    {
        readonly Biquad _hp1, _hp2, _lp1, _lp2;
        readonly float _drive, _norm, _noise;
        readonly bool _crackleOnly;
        readonly float _crackleLevel;
        readonly int _rate;
        int _burst, _untilBurst;
        float _burstAmp;
        uint _rng;

        public RadioToneFilter(VoiceConfig c, int outRate, uint seed)
        {
            _hp1 = Biquad.HighPass(outRate, c.highPassHz);
            _hp2 = Biquad.HighPass(outRate, c.highPassHz);
            _lp1 = Biquad.LowPass(outRate, c.lowPassHz);
            _lp2 = Biquad.LowPass(outRate, c.lowPassHz);
            _drive = Math.Max(1f, c.drive);
            _norm = 1f / (float)Math.Tanh(_drive);
            _noise = c.noiseBed;
            _crackleOnly = c.radioCrackleOnly;
            _crackleLevel = c.crackleLevel;
            _rate = outRate;
            _rng = seed == 0 ? 0x1234567u : seed;
            _untilBurst = outRate / 2;
        }

        float Noise()
        {
            _rng ^= _rng << 13; _rng ^= _rng >> 17; _rng ^= _rng << 5;
            return _rng / 2147483648f - 1f;
        }

        /// <param name="voice">음성 샘플</param>
        /// <param name="squelch">스퀠치 효과음 샘플 (같은 대역으로 깎이도록 필터 앞에서 섞는다)</param>
        /// <param name="channelOpen">채널이 열려 있는 동안만 잡음 베드를 깐다</param>
        public float Process(float voice, float squelch, bool channelOpen)
        {
            if (_crackleOnly)
            {
                // 목소리는 그대로, 잡음·스퀠치·지글거림만 무전 대역으로 깎아서 얹는다
                float hiss = squelch + (channelOpen ? Noise() * _noise + Crackle() : 0f);
                return voice + _lp2.Process(_lp1.Process(_hp2.Process(_hp1.Process(hiss))));
            }
            float x = voice + squelch + (channelOpen ? Noise() * _noise : 0f);
            x = _lp2.Process(_lp1.Process(_hp2.Process(_hp1.Process(x))));
            return (float)Math.Tanh(x * _drive) * _norm;
        }

        float Rand01() { return (Noise() + 1f) * 0.5f; }

        /// <summary>0.3~1.5초마다 15~65ms 짜리 불규칙한 지글거림 ("지지직")</summary>
        float Crackle()
        {
            if (_burst > 0)
            {
                _burst--;
                float n = Noise();
                return (Math.Abs(n) > 0.6f ? n : n * 0.25f) * _burstAmp;
            }
            if (--_untilBurst <= 0)
            {
                _burst = (int)(_rate * (0.015f + 0.05f * Rand01()));
                _burstAmp = _crackleLevel * (0.4f + 0.6f * Rand01());
                _untilBurst = (int)(_rate * (0.3f + 1.2f * Rand01()));
            }
            return 0f;
        }

        /// <summary>버퍼 단위 처리 (봇 합성음 미리듣기 등 오프라인 용도)</summary>
        public void Process(float[] buf, int count)
        {
            for (int i = 0; i < count; i++) buf[i] = Process(buf[i], 0f, true);
        }
    }

    /// <summary>
    /// 스퀠치·잡음을 절차적으로 생성 (VOI-408) — 오디오 파일 없이, 할당 없이.
    /// Open: 채널이 열릴 때 짧은 "칙", Close: 닫힐 때 "치익" 꼬리 + 로저 비프.
    /// </summary>
    public sealed class ProceduralSquelch
    {
        readonly int _openLen, _closeLen;
        readonly float _level, _toneInc;
        int _remain, _len;
        bool _closing;
        uint _rng;
        float _phase;

        public bool Busy => _remain > 0;

        public ProceduralSquelch(int outRate, int openMs, int closeMs, float level, uint seed)
        {
            _openLen = Math.Max(1, outRate * openMs / 1000);
            _closeLen = Math.Max(1, outRate * closeMs / 1000);
            _level = level;
            _toneInc = (float)(2 * Math.PI * 1250.0 / outRate);
            _rng = seed == 0 ? 0xBADC0DEu : seed;
        }

        public void Open() { _closing = false; _len = _remain = _openLen; }
        public void Close() { _closing = true; _len = _remain = _closeLen; _phase = 0f; }

        public float Next()
        {
            if (_remain <= 0) return 0f;
            float t = 1f - (float)_remain / _len;
            _remain--;

            _rng ^= _rng << 13; _rng ^= _rng >> 17; _rng ^= _rng << 5;
            float n = _rng / 2147483648f - 1f;

            float env;
            if (!_closing) env = t < 0.1f ? t / 0.1f : 1f - (t - 0.1f) / 0.9f;
            else { env = 1f - t; env *= env; }

            float s = n * env;
            if (_closing && t < 0.3f)
            {
                _phase += _toneInc;
                if (_phase > 6.2831853f) _phase -= 6.2831853f;
                s += 0.7f * (float)Math.Sin(_phase) * (1f - t / 0.3f);
            }
            return s * _level;
        }
    }
}
