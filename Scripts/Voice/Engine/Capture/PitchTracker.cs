using System;

namespace CTT.Voice
{
    /// <summary>
    /// 마이크 음높이(F0) 추적 — 최근 유성음 프레임들의 "중앙값"을 낸다 (가끔 생기는 옥타브 오류에 강함).
    /// VoiceMasks 모델용 피치 이동량 = round(12·log2(목표 음높이 / 내 중앙 음높이)) 를 계산하는 데 쓴다 (팀원 README 규칙).
    /// 정규화 자기상관 40ms 창, 70~400Hz. 메인 스레드, 할당 없음.
    /// </summary>
    public sealed class PitchTracker
    {
        readonly int _sr, _minLag, _maxLag;
        readonly float[] _hist;
        readonly double[] _cum;
        float[] _r = new float[1];
        readonly float[] _ring;
        readonly float[] _sorted;
        int _ringCount, _ringIdx, _sinceMedian;

        public float LastF0 { get; private set; }
        /// <summary>마지막 프레임의 정규화 자기상관 최댓값 (0~1). 클수록 음높이가 뚜렷한 소리(목소리). 잡음이 섞이면 작아진다</summary>
        public float LastCorr { get; private set; }
        readonly float _voicing;
        /// <summary>최근 유성음(최대 ringSize 프레임 ≈ 3초)의 중앙 음높이. 아직 모르면 0</summary>
        public float MedianF0 { get; private set; }
        public int VoicedCount { get; private set; }

        /// <param name="voicingThreshold">이 자기상관 이상이면 유성음으로 본다 (기본 0.6). 잡음 속 말소리 감지용은 낮게</param>
        public PitchTracker(int sampleRate, int ringSize = 150, float voicingThreshold = 0.6f)
        {
            _sr = sampleRate;
            _voicing = voicingThreshold;
            _hist = new float[sampleRate * 40 / 1000];
            _cum = new double[_hist.Length + 1];
            _minLag = sampleRate / 400;
            _maxLag = sampleRate / 70;
            _ring = new float[ringSize];
            _sorted = new float[ringSize];
        }

        /// <summary>원음 프레임을 넣는다 (변조 전)</summary>
        public void Push(float[] x, int n)
        {
            int H = _hist.Length;
            if (n >= H) Array.Copy(x, n - H, _hist, 0, H);
            else { Array.Copy(_hist, n, _hist, 0, H - n); Array.Copy(x, 0, _hist, H - n, n); }

            float f0 = Detect();
            LastF0 = f0;
            if (f0 <= 0f) return;
            VoicedCount++;
            _ring[_ringIdx] = f0;
            _ringIdx = (_ringIdx + 1) % _ring.Length;
            if (_ringCount < _ring.Length) _ringCount++;
            if (++_sinceMedian >= 10 || MedianF0 <= 0f)
            {
                _sinceMedian = 0;
                Array.Copy(_ring, _sorted, _ringCount);
                Array.Sort(_sorted, 0, _ringCount);
                MedianF0 = _sorted[_ringCount / 2];
            }
        }

        float Detect()
        {
            int H = _hist.Length;
            _cum[0] = 0;
            for (int i = 0; i < H; i++) _cum[i + 1] = _cum[i] + _hist[i] * (double)_hist[i];
            LastCorr = 0f;
            if (_cum[H] / H < 1e-5) return 0f; // 조용함

            int maxLag = Math.Min(_maxLag, H - 32);
            if (_r.Length < maxLag + 2) _r = new float[maxLag + 2];
            var r = _r;
            Array.Clear(r, 0, r.Length);
            float best = 0f; int bestLag = 0;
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
            LastCorr = best;
            if (best < _voicing || bestLag == 0) return 0f;
            double p = bestLag;
            if (bestLag > _minLag && bestLag < maxLag)
            {
                double a = r[bestLag - 1], b = r[bestLag], c = r[bestLag + 1];
                double d = a - 2 * b + c;
                if (Math.Abs(d) > 1e-9) p = bestLag + 0.5 * (a - c) / d;
            }
            return (float)(_sr / p);
        }
    }
}
