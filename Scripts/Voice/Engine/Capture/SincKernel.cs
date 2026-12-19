using System;

namespace CTT.Voice
{
    /// <summary>
    /// 고품질 리샘플링용 보간 커널 (윈도 sinc + 카이저 창). 마이크 48k→16k 와 재생 16k→48k 에 같이 쓴다.
    /// h(d) = c·sinc(c·d)·kaiser(d/Half),  d = 입력 샘플 단위 거리, c = 2·차단주파수 / 입력 샘플레이트.
    /// 표로 미리 계산(입력 샘플 1칸당 Res 개)해 두고 선형 보간으로 읽는다. 만든 뒤에는 읽기 전용 → 오디오 스레드에서 써도 안전, 할당 없음.
    /// </summary>
    public sealed class SincKernel
    {
        public const int Res = 512;
        /// <summary>커널 반폭 (입력 샘플). 출력 하나에 2·Half 개 입력을 섞는다</summary>
        public readonly int Half;
        readonly float[] _t;

        public SincKernel(double c, int half, double beta)
        {
            Half = half;
            _t = new float[half * Res + 2];
            double i0b = I0(beta);
            for (int j = 0; j < _t.Length; j++)
            {
                double d = (double)j / Res;
                double r = d / half;
                double w = r >= 1.0 ? 0.0 : I0(beta * Math.Sqrt(1.0 - r * r)) / i0b;
                double x = Math.PI * c * d;
                double s = j == 0 ? 1.0 : Math.Sin(x) / x;
                _t[j] = (float)(c * s * w);
            }
        }

        /// <summary>거리 d (입력 샘플 단위, 음수 가능) 에서의 커널 값</summary>
        public float At(double d)
        {
            if (d < 0) d = -d;
            double p = d * Res;
            int j = (int)p;
            if (j >= _t.Length - 1) return 0f;
            float f = (float)(p - j);
            return _t[j] + (_t[j + 1] - _t[j]) * f;
        }

        /// <summary>카이저 창 β — 원하는 저지대역 감쇠(dB)로부터 (Kaiser 공식)</summary>
        public static double BetaFor(double attenDb) =>
            attenDb > 50 ? 0.1102 * (attenDb - 8.7) : attenDb >= 21 ? 0.5842 * Math.Pow(attenDb - 21, 0.4) + 0.07886 * (attenDb - 21) : 0.0;

        /// <summary>감쇠 attenDb, 전이대역 폭 df(Hz) 를 만족하는 반폭 (입력 레이트 fs 기준 샘플 수)</summary>
        public static int HalfFor(double attenDb, double df, double fs) =>
            Math.Max(4, (int)Math.Ceiling((attenDb - 8.0) / (2.285 * 2.0 * Math.PI * df / fs) * 0.5));

        static double I0(double x)
        {
            double s = 1, t = 1;
            for (int k = 1; k < 60; k++)
            {
                double h = x / (2 * k);
                t *= h * h;
                s += t;
                if (t < 1e-14 * s) break;
            }
            return s;
        }
    }
}
