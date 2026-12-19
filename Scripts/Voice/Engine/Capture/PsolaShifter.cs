using System;

namespace CTT.Voice
{
    /// <summary>
    /// 실시간 TD-PSOLA 피치 이동 — 성대 펄스 하나하나(한 주기)를 잘라서 간격만 좁히거나 넓혀 다시 붙인다.
    /// 팀원 VoiceMasks 모델 입력용 (모델이 음높이를 학습하지 않아서 넣기 전에 목표 음높이 근처로 옮겨야 함).
    ///
    /// v2 (10/19 저녁) — "계단처럼 끊기는 디지털 소리" 대책:
    ///  ▸ 음높이를 20ms 프레임마다 한 번(계단) 받던 것을 → 내부에서 5ms 마다 직접 재고, 샘플 단위로 이어지게 보간
    ///  ▸ 유성/무성 판정에 히스테리시스 + 짧은(≤15ms) 무성 구멍 메우기 → 말 도중 원래 음높이로 툭 떨어지는 현상 제거
    ///  ▸ 조각 위치를 '가장 큰 봉우리' 대신 '직전 조각과 파형이 가장 닮은 곳'으로 → 조각 사이 어긋남(거칠고 디지털 같은 소리) 감소
    ///  ▸ 옥타브 튐 방지: 직전 주기 ±20% 후보 우선, 3점 중앙값
    ///  ▸ 이동량(반음)이 바뀌어도 약 80ms 에 걸쳐 미끄러지듯 바뀜
    /// 고정 지연 Delay 샘플(16k 기준 892 = 56ms, 예전 600). 메인 스레드, 할당 없음. 시험: 30초 처리 약 1.1초(mono)
    /// 효과(10/19 녹음 5개): 피치 이동 후 주기성 0.62→0.72 (원음 0.69), LLVC 출력 0.71→0.78
    /// </summary>
    public sealed class PsolaShifter
    {
        const int N = 1 << 15, Mask = N - 1;
        const int Hop = 80;                 // 음높이 측정 간격 5ms
        const int HN = 1 << 10, HMask = HN - 1;
        const int Win = 512;                // 측정 창 32ms
        const int Tuv = 128;                // 무성음 조각 반길이
        const int Gap = 3;                  // 메울 수 있는 무성 구멍 (Hop 단위, 15ms)
        const float VOn = 0.6f, VKeep = 0.4f;

        readonly int _sr, _minLag, _maxLag, _look;
        readonly float[] _in = new float[N], _out = new float[N];
        readonly float[] _rawT = new float[HN];   // 홉별 측정 주기 (0 = 무성)
        readonly float[] _T = new float[HN];      // 정리된 주기
        readonly float[] _r;
        readonly float[] _win = new float[Win], _dec = new float[Win / 2], _rf = new float[16];
        readonly double[] _cum = new double[Win / 2 + 1];
        long _t;            // 들어온 입력 샘플 수
        long _hA;           // 다음에 측정할 홉 번호
        long _hF;           // 다음에 정리할 홉 번호
        double _syn;        // 다음 합성 위치
        long _lastA = long.MinValue;
        bool _vPrev;
        float _tPrev;
        float _ratio = 1f, _ratioTarget = 1f;

        public int Delay { get; }
        /// <summary>음색(포먼트) 이동 배율. 1 = 그대로, 1.15~1.2 = 여성 쪽 (조각을 그만큼 압축해서 붙임). 보이스 체인저 모델 없이 쓸 때용</summary>
        public float Formant { get => _formant; set => _formant = Math.Max(0.75f, Math.Min(1.3f, value)); }
        float _formant = 1f;
        public float Semitones { get; private set; }

        public PsolaShifter(int sampleRate = 16000, int delay = 0)
        {
            _sr = sampleRate;
            _minLag = sampleRate / 400;
            _maxLag = sampleRate / 70;
            _r = new float[_maxLag / 2 + 4];
            // 합성 위치는 입력보다 이만큼 뒤에서 따라간다: (측정 창 절반 + 구멍 메우기·중앙값) 과 (조각이 읽는 앞쪽 입력) 중 큰 쪽
            _look = Math.Max(2 * _maxLag + 80, Win / 2 + (Gap + 2) * Hop);
            Delay = Math.Max(delay, _look + _maxLag + 8);
        }

        public void SetSemitones(float st)
        {
            Semitones = st;
            _ratioTarget = (float)Math.Pow(2.0, st / 12.0);
        }

        public void Reset()
        {
            Array.Clear(_in, 0, N); Array.Clear(_out, 0, N);
            Array.Clear(_rawT, 0, HN); Array.Clear(_T, 0, HN);
            _t = 0; _hA = 0; _hF = 0; _syn = 0; _lastA = long.MinValue;
            _vPrev = false; _tPrev = 0f;
            _ratio = _ratioTarget;
        }

        /// <summary>예전 호출 형태 호환 (f0 는 무시 — 내부에서 직접 잰다)</summary>
        public void Process(float[] x, int n, float f0) => Process(x, n);

        /// <summary>제자리 처리: x[0..n) 를 Delay 만큼 늦은, 피치 이동된 소리로 바꾼다</summary>
        public void Process(float[] x, int n)
        {
            for (int i = 0; i < n; i++) _in[(int)((_t + i) & Mask)] = x[i];
            _t += n;

            // 1) 5ms 마다 주기 측정 (창 중심 = 홉 번호 × Hop)
            while (_hA * Hop + Win / 2 <= _t)
            {
                _rawT[(int)(_hA & HMask)] = Measure(_hA * Hop);
                _hA++;
            }
            // 2) 정리: 구멍 메우기 + 중앙값 (앞쪽 Gap+1 홉이 측정돼 있어야 함)
            while (_hF + Gap + 1 < _hA) { _T[(int)(_hF & HMask)] = Finalize(_hF); _hF++; }

            // 3) 합성 마크마다 한 주기 조각을 붙인다
            while (_syn + _look < _t && (long)(_syn / Hop) + 1 < _hF)
            {
                long sp = (long)Math.Round(_syn);
                float pa = PeriodAt(sp);
                bool voiced = pa > 0f;
                int Ta = voiced ? (int)Math.Round(pa) : Tuv;

                // 이동량은 조각마다 조금씩 목표로 (약 80ms)
                _ratio += (_ratioTarget - _ratio) * Math.Min(1f, Ta / (0.08f * _sr));
                float r = voiced ? _ratio : 1f;

                long a;
                if (voiced)
                {
                    if (_lastA == long.MinValue || Math.Abs(_lastA - sp) > 2 * Ta)
                    {
                        // 새 유성 구간 시작: 가장 큰 봉우리
                        long lo = sp - Ta / 2, hi = sp + Ta / 2, best = sp; float bv = float.MinValue;
                        for (long j = lo; j <= hi; j++) { float v = _in[(int)(j & Mask)]; if (v > bv) { bv = v; best = j; } }
                        a = best;
                        _lastA = a;
                    }
                    else if (_lastA + Ta / 2 < sp)
                    {
                        // 다음 주기: 예측 위치 ±Ta/4 안에서 직전 조각과 파형이 가장 닮은 곳 (봉우리 하나만 보면 잡음에 흔들림)
                        long prev = _lastA, a0 = _lastA;
                        while (a0 + Ta / 2 < sp) a0 += Ta;
                        int R = Math.Max(2, Ta / 4), Hw = Ta / 2;
                        long best = a0; double bv = double.MinValue;
                        for (int d = -R; d <= R; d++)
                        {
                            long c = a0 + d;
                            double num = 0, en = 1e-9;
                            for (int i = -Hw; i < Hw; i++)
                            {
                                float u = _in[(int)((c + i) & Mask)], v = _in[(int)((prev + i) & Mask)];
                                num += u * (double)v; en += u * (double)u;
                            }
                            double sc = num / Math.Sqrt(en);
                            if (sc > bv) { bv = sc; best = c; }
                        }
                        a = best;
                        _lastA = a;
                    }
                    else a = _lastA;
                }
                else { a = sp; _lastA = long.MinValue; }

                int L = 2 * Ta;
                double hop = Ta / r;
                // 음량 보정: 펄스 수가 r 배가 되므로 조각마다 1/√r → 전체 세기 유지 (예전 1/r 은 약 4dB 작아졌음)
                float g = (float)(1.0 / Math.Sqrt(r));
                float fm = _formant;
                if (fm == 1f)
                    for (int i = 0; i < L; i++)
                    {
                        float w = 0.5f - 0.5f * (float)Math.Cos(2.0 * Math.PI * (i + 1) / (L + 1));
                        _out[(int)((sp - Ta + i) & Mask)] += _in[(int)((a - Ta + i) & Mask)] * w * g;
                    }
                else
                {
                    // 포먼트 이동: 조각 안의 파형을 fm 배 빠르게 읽는다 (선형 보간). 고음 쪽 접힘 방지로 fm>1 이면 약간 부드럽게
                    float gf = g * (float)Math.Sqrt(fm);
                    for (int i = 0; i < L; i++)
                    {
                        float w = 0.5f - 0.5f * (float)Math.Cos(2.0 * Math.PI * (i + 1) / (L + 1));
                        double q = a + (i - Ta) * (double)fm;
                        long qi = (long)Math.Floor(q); float fr = (float)(q - qi);
                        float s0 = _in[(int)(qi & Mask)], s1 = _in[(int)((qi + 1) & Mask)];
                        _out[(int)((sp - Ta + i) & Mask)] += (s0 + (s1 - s0) * fr) * w * gf;
                    }
                }
                _syn += hop;
            }

            // 4) 내보내기: [t - Delay - n, t - Delay)
            long e0 = _t - Delay - n;
            for (int i = 0; i < n; i++)
            {
                long p = e0 + i;
                if (p < 0) { x[i] = 0f; continue; }
                int k = (int)(p & Mask);
                x[i] = _out[k];
                _out[k] = 0f;
            }
        }

        /// <summary>위치 p 의 주기 — 홉 사이 선형 보간 (한쪽만 유성이면 그쪽 값, 둘 다 무성이면 0)</summary>
        float PeriodAt(long p)
        {
            long h = p / Hop;
            float f = (float)(p - h * Hop) / Hop;
            float a = _T[(int)(h & HMask)], b = _T[(int)((h + 1) & HMask)];
            if (a > 0f && b > 0f) return a + (b - a) * f;
            if (a > 0f) return f < 0.5f ? a : 0f;
            if (b > 0f) return f >= 0.5f ? b : 0f;
            return 0f;
        }

        float Finalize(long h)
        {
            float c = _rawT[(int)(h & HMask)];
            if (c <= 0f)
            {
                // 짧은 무성 구멍: 앞뒤 Gap 홉 안에 유성이 있으면 메운다
                float before = 0f, after = 0f; int db = 0, da = 0;
                for (int k = 1; k <= Gap && h - k >= 0; k++) { float v = _T[(int)((h - k) & HMask)]; if (v > 0f) { before = v; db = k; break; } }
                for (int k = 1; k <= Gap; k++) { float v = _rawT[(int)((h + k) & HMask)]; if (v > 0f) { after = v; da = k; break; } }
                if (before > 0f && after > 0f && db + da <= Gap + 1) return before + (after - before) * db / (db + da);
                return 0f;
            }
            // 3점 중앙값 (튀는 값 제거). 이웃이 무성이면 자기 값
            float p = h > 0 ? _rawT[(int)((h - 1) & HMask)] : 0f, q = _rawT[(int)((h + 1) & HMask)];
            if (p > 0f && q > 0f) return Math.Max(Math.Min(p, q), Math.Min(Math.Max(p, q), c));
            return c;
        }

        /// <summary>창 중심 c 에서 주기(샘플) 측정. 무성이면 0.
        /// 계산량을 줄이려고 절반 레이트(8k)에서 정규화 자기상관으로 찾고, 원래 레이트에서 ±2 샘플만 다듬는다</summary>
        float Measure(long c)
        {
            long s0 = c - Win / 2;
            if (s0 < 0) { _vPrev = false; return 0f; }
            var w = _win; var d = _dec; var ce = _cum;
            double e = 0;
            for (int i = 0; i < Win; i++) { float v = _in[(int)((s0 + i) & Mask)]; w[i] = v; e += v * (double)v; }
            if (e / Win < 2e-6) { _vPrev = false; return 0f; }

            // 1/2 데시메이션 ([1 2 1]/4 저역통과)
            int M = Win / 2;
            for (int i = 0; i < M; i++)
            {
                int k = 2 * i;
                float l = k > 0 ? w[k - 1] : w[k], r = k + 1 < Win ? w[k + 1] : w[k];
                d[i] = 0.25f * l + 0.5f * w[k] + 0.25f * r;
            }
            ce[0] = 0; for (int i = 0; i < M; i++) ce[i + 1] = ce[i] + d[i] * (double)d[i];

            int minL = Math.Max(2, _minLag / 2), maxL = Math.Min(_maxLag / 2 + 1, M - 32);
            float best = 0f; int bestLag = 0;
            for (int lag = minL; lag <= maxL; lag++)
            {
                double num = 0; int len = M - lag;
                for (int i = 0; i < len; i++) num += d[i] * (double)d[i + lag];
                float rr = (float)(num / Math.Sqrt(ce[len] * (ce[M] - ce[lag]) + 1e-12));
                _r[lag] = rr;
                if (rr > best) { best = rr; bestLag = lag; }
            }
            if (bestLag == 0) { _vPrev = false; return 0f; }

            // 옥타브 아래(주기 2배) 오검출 방지: 절반 주기 근처가 거의 같은 값이면 그쪽
            int half = bestLag / 2;
            if (half >= minL)
            {
                int hb = half; for (int l = Math.Max(minL, half - 1); l <= Math.Min(maxL, half + 1); l++) if (_r[l] > _r[hb]) hb = l;
                if (_r[hb] > 0.9f * best) { bestLag = hb; best = _r[hb]; }
            }
            // 직전 주기 ±20% 안에 충분히 좋은 후보가 있으면 연속성 우선
            if (_vPrev && _tPrev > 0f)
            {
                int lo = Math.Max(minL, (int)(_tPrev * 0.4f)), hi = Math.Min(maxL, (int)(_tPrev * 0.6f) + 1);
                int cb = 0; float cv = 0f;
                for (int l = lo; l <= hi; l++) if (_r[l] > cv) { cv = _r[l]; cb = l; }
                if (cb > 0 && cv > 0.85f * best) { bestLag = cb; best = cv; }
            }

            bool voiced = best >= (_vPrev ? VKeep : VOn);
            _vPrev = voiced;
            if (!voiced) return 0f;

            // 원래 레이트에서 2·lag ±2 다듬기 + 포물선 보간
            int L0 = Math.Max(_minLag, 2 * bestLag - 2), L1 = Math.Min(Math.Min(_maxLag, Win - 64), 2 * bestLag + 2);
            int bl = L0; float bvv = float.MinValue;
            for (int lag = L0 - 1; lag <= L1 + 1; lag++)
            {
                double num = 0, e1 = 0, e2 = 0; int len = Win - lag;
                for (int i = 0; i < len; i++) { float u = w[i], v = w[i + lag]; num += u * (double)v; e1 += u * (double)u; e2 += v * (double)v; }
                float rr = (float)(num / Math.Sqrt(e1 * e2 + 1e-12));
                _rf[lag - L0 + 1] = rr;
                if (lag >= L0 && lag <= L1 && rr > bvv) { bvv = rr; bl = lag; }
            }
            double pl = bl;
            {
                double ra = _rf[bl - L0], rb = _rf[bl - L0 + 1], rc = _rf[bl - L0 + 2];
                double dd = ra - 2 * rb + rc;
                if (Math.Abs(dd) > 1e-9) { double off = 0.5 * (ra - rc) / dd; if (off > -1 && off < 1) pl = bl + off; }
            }
            _tPrev = (float)pl;
            return (float)pl;
        }
    }
}
