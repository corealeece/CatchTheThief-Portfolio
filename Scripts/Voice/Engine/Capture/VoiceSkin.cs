using System;

namespace CTT.Voice
{
    /// <summary>
    /// 보이스 스킨 (DSP 폴백) — 모든 송신 음성(사람 마이크·봇 합성음)의 음높이를 슬롯별로 바꾼다.
    /// 목적: "누구 목소리인지"로 사람/AI 를 가리지 못하게 한다. 3명이 서로 아는 사이면
    /// 모르는 목소리 = 봇이 되기 때문에, 사람 목소리도 똑같이 변조해야 한다 (전원 음성 변조 원칙).
    ///
    /// 방식: 딜레이 라인 피치 시프터 — 40ms 창 두 개를 반 주기 어긋나게 읽고 삼각 창으로 섞는다.
    /// 추가 지연 약 20~40ms (무전 중계 960ms 안에 묻힌다). 무전 필터 뒤에서는 인공음 티가 거의 안 난다.
    /// 설계서의 VoiceSkinProcessor(GPU 없을 때 DSP 폴백)에 해당. GPU 음성 변환(seed-vc)은 별도.
    /// 메인 스레드 전용, 할당 없음.
    /// </summary>
    public sealed class VoiceSkin
    {
        readonly float[] _buf;
        readonly int _mask, _win;
        int _w;
        double _phase;
        float _ratio = 1f;

        public float Semitones { get; private set; }

        // ── 억양 폭 압축 (사람·AI 공통) ──
        // 문장 안에서 오르내리는 음높이(F0)를 화자의 평균 쪽으로 끌어당긴다.
        // TTS 특유의 일정한 낭독 억양과 사람의 억양 차이를 줄이는 것이 목적.
        /// <summary>1 = 원래 억양 그대로, 0.5 = 오르내림 폭 절반, 0 = 완전 단조</summary>
        public float IntonationKeep = 1f;
        public float LastF0 { get; private set; }

        // ── 목표 높이 맞추기 (사람·AI 공통) ──
        // 원래 목소리 높낮이와 상관없이, 평균 높이를 TargetF0 로, 억양 폭을 TargetIntonationSt 로 맞춘다.
        // "AI 목소리가 더 낮다 / 더 출렁인다" 같은 단서를 지우는 것이 목적.
        /// <summary>0 보다 크면 평균 높이(Hz)를 이 값으로 맞춘다. 0 이면 Semitones 고정 이동</summary>
        public float TargetF0 = 0f;
        /// <summary>0 보다 크면 억양 폭(표준편차, 반음)을 이 값으로 맞춘다. 0 이면 IntonationKeep 비율</summary>
        public float TargetIntonationSt = 0f;
        /// <summary>디버그용: 지금 화자의 억양 폭(표준편차, 반음)과 실제로 쓰는 억양 유지 비율</summary>
        public float IntonationStdSt { get; private set; }
        public float EffectiveKeep { get; private set; } = 1f;
        public float MeanF0 => _haveMean ? (float)Math.Exp(_logMean) : 0f;

        readonly int _sr;
        readonly float[] _hist;      // F0 분석용 최근 입력 40ms
        readonly double[] _cum;      // 제곱 누적합 (구간 에너지를 O(1) 로)
        readonly int _minLag, _maxLag;
        double _logMean;
        bool _haveMean;
        float _intonRatio = 1f;      // 억양 보정 배율 (프레임마다 부드럽게 바뀜)
        float[] _r = new float[1];   // 자기상관 결과 (프레임마다 재사용)
        int _voiced;                 // 지금까지 유성음 프레임 수 (평균이 처음에 빨리 자리 잡게)
        float _prevTotal = 1f;
        double _logVar;              // 억양 폭 추적 (log F0 분산)
        float _meanRatio = 1f;       // 평균 높이 보정 배율 (천천히 바뀜)

        public VoiceSkin(int sampleRate, float semitones, int windowMs = 40)
        {
            _win = Math.Max(64, sampleRate * windowMs / 1000);
            int size = 1;
            while (size < _win * 4) size <<= 1;
            _buf = new float[size];
            _mask = size - 1;
            _sr = sampleRate;
            _hist = new float[sampleRate * 40 / 1000];
            _cum = new double[_hist.Length + 1];
            _minLag = sampleRate / 400;   // 400 Hz
            _maxLag = sampleRate / 70;    // 70 Hz
            SetSemitones(semitones);
            _prevTotal = _ratio;
        }

        public void SetSemitones(float st)
        {
            Semitones = st;
            _ratio = (float)Math.Pow(2.0, st / 12.0);
        }

        /// <summary>제자리 처리. x[0..n) 를 변조된 소리로 덮어쓴다.</summary>
        /// <summary>제자리 처리. x[0..n) 를 변조된 소리로 덮어쓴다.</summary>
        public void Process(float[] x, int n)
        {
            // 1) 이번 프레임의 억양 보정 배율 결정
            bool analyze = IntonationKeep < 0.999f || TargetF0 > 0f || TargetIntonationSt > 0f;
            if (analyze) UpdateIntonation(x, n);
            else _intonRatio += (1f - _intonRatio) * 0.5f;

            float baseRatio = TargetF0 > 0f ? _meanRatio : _ratio;
            float target = baseRatio * _intonRatio;
            if (Math.Abs(target - 1f) < 0.001f && Math.Abs(_prevTotal - 1f) < 0.001f) { Bypass(x, n); return; }

            // 2) 딜레이 라인 피치 시프트 — 배율은 프레임 안에서 직선으로 이어지게 (뚝 끊김 방지)
            for (int i = 0; i < n; i++)
            {
                _buf[_w & _mask] = x[i];
                float r = _prevTotal + (target - _prevTotal) * (i + 1) / n;

                double p1 = _phase;
                double p2 = p1 + 0.5; if (p2 >= 1.0) p2 -= 1.0;
                float g1 = 1f - Math.Abs(2f * (float)p1 - 1f); // 삼각 창 — 두 창의 합은 항상 1
                float g2 = 1f - g1;
                x[i] = Read(p1 * _win) * g1 + Read(p2 * _win) * g2;

                _phase += (1.0 - r) / _win; // 음높이를 올리면 지연이 줄어드는 방향으로 읽는다
                if (_phase >= 1.0) _phase -= 1.0;
                else if (_phase < 0.0) _phase += 1.0;
                _w++;
            }
            _prevTotal = target;
        }

        /// <summary>변조 없음 — 버퍼만 채워둔다 (나중에 변조가 켜져도 끊기지 않게)</summary>
        void Bypass(float[] x, int n)
        {
            for (int i = 0; i < n; i++) _buf[(_w++) & _mask] = x[i];
        }

        void UpdateIntonation(float[] x, int n)
        {
            // 분석 버퍼를 밀고 새 입력을 뒤에 붙인다 (변조 전 원음으로 분석)
            int H = _hist.Length;
            if (n >= H) Array.Copy(x, n - H, _hist, 0, H);
            else { Array.Copy(_hist, n, _hist, 0, H - n); Array.Copy(x, 0, _hist, H - n, n); }

            float f0 = DetectF0();
            LastF0 = f0;
            float want = 1f;
            if (f0 > 0f)
            {
                double lf = Math.Log(f0);
                _voiced++;
                if (!_haveMean) { _logMean = lf; _haveMean = true; }
                else _logMean += (lf - _logMean) * Math.Max(0.01, 1.0 / _voiced); // 처음에는 단순 평균, 이후 약 2초 기억

                // 억양 폭: 평균에서 얼마나 벗어나는지의 분산을 같은 속도로 추적
                double dev = lf - _logMean;
                _logVar += (dev * dev - _logVar) * Math.Max(0.01, 1.0 / _voiced);
                double stdSt = Math.Sqrt(Math.Max(0.0, _logVar)) * 12.0 / Math.Log(2.0);
                IntonationStdSt = (float)stdSt;

                float keep = IntonationKeep;
                if (TargetIntonationSt > 0f && _voiced > 10 && stdSt > 0.05)
                    keep = (float)Math.Min(1.0, TargetIntonationSt / stdSt); // 많이 출렁이는 사람(=TTS)일수록 더 눌린다
                EffectiveKeep = keep;

                double targetLog = _logMean + dev * keep;  // 평균 쪽으로 당긴 목표
                want = (float)Math.Exp(targetLog - lf);
                if (want < 0.75f) want = 0.75f; else if (want > 1.33f) want = 1.33f;

                // 평균 높이: 화자 평균을 목표 높이로 옮기는 배율 (최대 ±12반음, 천천히)
                if (TargetF0 > 0f)
                {
                    float mr = (float)Math.Exp(Math.Log(TargetF0) - _logMean);
                    if (mr < 0.5f) mr = 0.5f; else if (mr > 2f) mr = 2f;
                    _meanRatio += (mr - _meanRatio) * 0.2f;
                }
            }
            _intonRatio += (want - _intonRatio) * (f0 > 0f ? 0.6f : 0.3f);
        }

        /// <summary>정규화 자기상관으로 F0 추정. 무성음·침묵이면 0.</summary>
        float DetectF0()
        {
            int H = _hist.Length;
            _cum[0] = 0;
            for (int i = 0; i < H; i++) _cum[i + 1] = _cum[i] + _hist[i] * (double)_hist[i];
            if (_cum[H] / H < 1e-6) return 0f; // 너무 조용함

            int maxLag = Math.Min(_maxLag, H - 32);
            float best = 0f; int bestLag = 0;
            if (_r.Length < maxLag + 2) _r = new float[maxLag + 2];
            var r = _r;
            Array.Clear(r, 0, r.Length);
            for (int lag = _minLag; lag <= maxLag; lag++)
            {
                double num = 0;
                int len = H - lag;
                for (int i = 0; i < len; i++) num += _hist[i] * (double)_hist[i + lag];
                double e1 = _cum[len], e2 = _cum[H] - _cum[lag];
                float v = (float)(num / Math.Sqrt(e1 * e2 + 1e-12));
                r[lag] = v;
                if (v > best) { best = v; bestLag = lag; }
            }
            if (best < 0.55f || bestLag == 0) return 0f;

            // 옥타브 오류 방지: 최고점의 90% 이상인 가장 짧은 주기를 고른다
            for (int lag = _minLag; lag < bestLag; lag++)
                if (r[lag] >= best * 0.9f && r[lag] >= r[lag - 1] && r[lag] >= r[lag + 1]) { bestLag = lag; break; }

            // 포물선 보간으로 주기를 소수점까지
            double p = bestLag;
            if (bestLag > _minLag && bestLag < maxLag)
            {
                double a = r[bestLag - 1], b = r[bestLag], c = r[bestLag + 1];
                double d = a - 2 * b + c;
                if (Math.Abs(d) > 1e-9) p = bestLag + 0.5 * (a - c) / d;
            }
            return (float)(_sr / p);
        }

        float Read(double delay)
        {
            double pos = _w - delay - 1.0;
            long i = (long)Math.Floor(pos);
            float t = (float)(pos - i);
            float a = _buf[(int)(i & _mask)], b = _buf[(int)((i + 1) & _mask)];
            return a + (b - a) * t;
        }
    }
}
