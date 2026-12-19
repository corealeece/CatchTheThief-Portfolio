using System;

namespace CTT.Voice
{
    /// <summary>
    /// 장치 샘플레이트 → 16kHz 스트리밍 변환 (VOI-205). 블록 경계에서도 이어지도록 상태를 유지한다.
    /// 장치가 바뀌어 샘플레이트가 달라지면 Rebuild (VOI-503, NFR-404).
    ///
    /// ▸ 고품질(기본, 10/19~): 윈도 sinc(카이저) FIR. 7.0kHz 까지 그대로 통과, 8kHz(16k 의 나이퀴스트) 부터 −80dB.
    ///   예전 방식(4차 IIR 7.2kHz + 3칸마다 하나 뽑기)은 8kHz 근처에서 거의 안 깎여서, 마이크의 8~16kHz 치찰음·바닥 잡음이
    ///   0~8kHz 로 접혀 들어와 "쉬익" 소리가 됐다 (김동규 분석). 48k→16k 처럼 정수배면 고정 탭 내적만 한다.
    ///   지연: 반폭 Half 샘플 (48k 기준 121샘플 = 2.5ms). 계산량: 출력 1개당 2·Half 곱셈 (메인 스레드 1~2%).
    /// ▸ hq=false: 예전 방식 그대로 (비교용).
    /// </summary>
    public sealed class Resampler
    {
        public int SourceRate { get; private set; }
        public int TargetRate { get; private set; }
        public bool HighQuality { get; }
        /// <summary>추가 지연 (원본 샘플 수)</summary>
        public int LatencySamples => HighQuality ? _half : 0;

        const double AttenDb = 80;

        double _step, _pos;

        // 고품질
        SincKernel _k;
        float[] _fixed;      // 정수배 다운샘플 전용 탭
        int _half;
        float[] _buf = new float[0];
        int _len;
        long _base;          // _buf[0] 의 절대 샘플 번호

        // 예전 방식
        float _prev;
        Biquad _aa1, _aa2;

        public Resampler(int sourceRate, int targetRate, bool hq = true)
        {
            HighQuality = hq;
            Rebuild(sourceRate, targetRate);
        }

        public void Rebuild(int sourceRate, int targetRate)
        {
            SourceRate = sourceRate;
            TargetRate = targetRate;
            _step = (double)sourceRate / targetRate;
            _pos = 0; _prev = 0;
            _k = null; _fixed = null; _aa1 = _aa2 = null;

            if (!HighQuality)
            {
                if (sourceRate > targetRate)
                {
                    _aa1 = Biquad.LowPass(sourceRate, targetRate * 0.45f);
                    _aa2 = Biquad.LowPass(sourceRate, targetRate * 0.45f);
                }
                return;
            }
            if (sourceRate == targetRate) return;

            int lower = Math.Min(sourceRate, targetRate);
            double fc = 0.46875 * lower;   // 16k 기준 7.5kHz (전이대역 가운데)
            double df = 0.0625 * lower;    // 전이대역 1kHz: 7.0kHz 통과 → 8.0kHz 차단
            _half = SincKernel.HalfFor(AttenDb, df, sourceRate);
            _k = new SincKernel(2.0 * fc / sourceRate, _half, SincKernel.BetaFor(AttenDb));

            if (sourceRate % targetRate == 0)
            {
                // 출력 위치가 항상 정수 → 탭 고정. j 번째 탭 = 거리 (Half-1-j)
                _fixed = new float[2 * _half];
                double sum = 0;
                for (int j = 0; j < _fixed.Length; j++) { _fixed[j] = _k.At(_half - 1 - j); sum += _fixed[j]; }
                for (int j = 0; j < _fixed.Length; j++) _fixed[j] = (float)(_fixed[j] / sum); // DC 이득 정확히 1
            }

            if (_buf.Length < 4 * _half + 4096) _buf = new float[4 * _half + 4096];
            Array.Clear(_buf, 0, _buf.Length);
            _len = _half;                  // 시작 전 과거 Half 샘플 = 무음
            _base = -_half;
        }

        /// <summary>입력 n 개에 대해 필요한 최대 출력 버퍼 크기</summary>
        public int MaxOutput(int n) => (int)(n / _step) + 2;

        /// <summary>
        /// src[0..n) 을 변환해 dst 에 쓰고 출력 개수를 반환. 고품질 모드는 src 를 건드리지 않는다
        /// (예전 방식은 안티앨리어싱 때문에 src 를 제자리에서 수정).
        /// </summary>
        public int Convert(float[] src, int n, float[] dst)
        {
            if (n <= 0) return 0;
            if (!HighQuality) return ConvertLegacy(src, n, dst);
            if (_k == null) { Array.Copy(src, dst, n); return n; }

            if (_len + n > _buf.Length) Array.Resize(ref _buf, (_len + n) * 2);
            Array.Copy(src, 0, _buf, _len, n);
            _len += n;
            long last = _base + _len - 1;

            int o = 0, H = _half, T = 2 * _half;
            var buf = _buf;
            while (true)
            {
                long ip = (long)Math.Floor(_pos);
                if (ip + H > last) break;
                int b0 = (int)(ip - H + 1 - _base);
                float acc = 0f;
                if (_fixed != null)
                {
                    var f = _fixed;
                    for (int j = 0; j < T; j++) acc += buf[b0 + j] * f[j];
                }
                else
                {
                    double fr = _pos - ip;
                    for (int j = 0; j < T; j++) acc += buf[b0 + j] * _k.At(H - 1 - j + fr);
                }
                dst[o++] = acc;
                _pos += _step;
            }

            // 다음 출력에 더는 필요 없는 앞부분 버리기
            long keep = (long)Math.Floor(_pos) - H + 1;
            int drop = (int)(keep - _base);
            if (drop > 0)
            {
                if (drop > _len) drop = _len;
                Array.Copy(buf, drop, buf, 0, _len - drop);
                _len -= drop;
                _base += drop;
            }
            // 위치 숫자가 끝없이 커지지 않게 (정밀도 유지) 기준을 당긴다
            if (_base > (1L << 40)) { _pos -= _base; _base = 0; }
            return o;
        }

        int ConvertLegacy(float[] src, int n, float[] dst)
        {
            if (_aa1 != null)
                for (int i = 0; i < n; i++) src[i] = _aa2.Process(_aa1.Process(src[i]));

            if (SourceRate == TargetRate) { Array.Copy(src, dst, n); return n; }

            int o = 0;
            double p = _pos;
            while (true)
            {
                int i = (int)p;
                if (i + 1 > n) break;
                float t = (float)(p - i);
                float a = i == 0 ? _prev : src[i - 1];
                float b = src[i];
                dst[o++] = a + (b - a) * t;
                p += _step;
            }
            _pos = p - n;
            _prev = src[n - 1];
            return o;
        }
    }
}
