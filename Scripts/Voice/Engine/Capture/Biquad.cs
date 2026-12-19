using System;

namespace CTT.Voice
{
    /// <summary>2차 IIR 필터 (RBJ Audio EQ Cookbook). 리샘플러 안티앨리어싱과 무전 음색에 공용.</summary>
    public sealed class Biquad
    {
        float _b0, _b1, _b2, _a1, _a2, _z1, _z2;

        public static Biquad LowPass(float fs, float fc, float q = 0.7071f) => Make(fs, fc, q, false);
        public static Biquad HighPass(float fs, float fc, float q = 0.7071f) => Make(fs, fc, q, true);

        static Biquad Make(float fs, float fc, float q, bool high)
        {
            fc = Math.Max(10f, Math.Min(fc, fs * 0.49f));
            double w0 = 2 * Math.PI * fc / fs, cos = Math.Cos(w0), alpha = Math.Sin(w0) / (2 * q);
            double a0 = 1 + alpha;
            double b0, b1, b2;
            if (high) { b0 = (1 + cos) / 2; b1 = -(1 + cos); b2 = (1 + cos) / 2; }
            else { b0 = (1 - cos) / 2; b1 = 1 - cos; b2 = (1 - cos) / 2; }
            return new Biquad
            {
                _b0 = (float)(b0 / a0), _b1 = (float)(b1 / a0), _b2 = (float)(b2 / a0),
                _a1 = (float)(-2 * cos / a0), _a2 = (float)((1 - alpha) / a0),
            };
        }

        /// <summary>Transposed Direct Form II. 할당 없음 — 오디오 스레드에서 사용 가능.</summary>
        public float Process(float x)
        {
            float y = _b0 * x + _z1;
            _z1 = _b1 * x - _a1 * y + _z2;
            _z2 = _b2 * x - _a2 * y;
            return y;
        }

        public void Reset() { _z1 = _z2 = 0f; }
    }
}
