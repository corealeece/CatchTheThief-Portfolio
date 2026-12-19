// 실시간 피치 이동 (16kHz, 학습 때 쓴 pitchshift.py 와 같은 알고리즘을 샘플 단위로 옮긴 것)
//
// 모델은 "이 방식으로 피치 이동된 입력"으로 학습했으므로, 게임에서도 반드시 이 클래스를 거쳐야 한다.
//   - 지연선 + 두 읽기 헤드 교차(sin^2 창). 창 길이 W = 현재 음성 주기의 정수배(약 20ms)
//   - 10ms(160샘플)마다 과거 소리만으로 YIN 음높이를 재서 W 갱신. 무성음이면 직전 W 유지
//   - 평균 지연 약 10ms
//
// 사용:
//   var ps = new VoicePitchShifter();
//   ps.Configure(semitones, userF0);      // 반음 수, 사용자 중앙 음높이(보정값, 모르면 150)
//   ps.Process(buf16, 0, n);              // 제자리 변환 (블록 크기 자유)
//   ps.F0Frame += f0 => ...;              // 10ms 마다 잰 음높이 (보정용, 무성음이면 호출 안 됨)
// 반음 수: VoicePitchShifter.SemitonesTo(targetF0, userF0)  (targetF0 = 화자 json 의 target_f0)
using System;

public sealed class VoicePitchShifter
{
    public const int SR = 16000;
    const int HOP = 160;                 // 10ms
    const int YIN_FRAME = 480;           // 30ms
    const double F0_MIN = 60.0, F0_MAX = 500.0;
    const double TARGET_WINDOW_MS = 20.0;
    const double YIN_THRESHOLD = 0.15;
    const int TMIN = 32;                 // int(16000/500)
    const int TMAX = 266;                // int(16000/60)
    const int NEED = YIN_FRAME + TMAX;   // 746
    const int RING = 4096, MASK = RING - 1;

    readonly float[] ring = new float[RING];
    readonly double[] seg = new double[NEED];
    readonly double[] d = new double[TMAX + 1];
    readonly double[] cmnd = new double[TMAX];
    long t;                // 지금까지 받은 샘플 수
    double phase;          // 읽기 헤드 위상 [0,1)
    double W, cur;         // 지금 쓰는 창 길이 / 마지막 유성음 기준 창 길이
    double ratio = 1.0;
    float semitones;

    /// 10ms 마다 유성음이면 잰 음높이(Hz)를 알려줌 (보정에 사용)
    public event Action<float> F0Frame;

    public VoicePitchShifter() { Configure(0f, 150f); }

    public float Semitones => semitones;

    /// 반음 수와 사용자 음높이(창 길이 시작값)를 정하고 상태를 초기화
    public void Configure(float semitones, float userF0)
    {
        this.semitones = semitones;
        ratio = Math.Pow(2.0, semitones / 12.0);
        Array.Clear(ring, 0, RING);
        t = 0;
        phase = 0;
        cur = W = WindowForF0(userF0 > 0 ? userF0 : 150.0);
    }

    /// 상태는 유지하고 반음 수만 바꿈 (보정이 끝났을 때 등)
    public void SetSemitones(float semitones)
    {
        this.semitones = semitones;
        ratio = Math.Pow(2.0, semitones / 12.0);
    }

    public static int SemitonesTo(float targetF0, float sourceF0, int limit = 14)
    {
        if (sourceF0 <= 0 || targetF0 <= 0) return 0;
        int s = (int)Math.Round(12.0 * Math.Log(targetF0 / sourceF0, 2.0));   // 짝수 반올림 = 파이썬 round
        return Math.Max(-limit, Math.Min(limit, s));
    }

    static double WindowForF0(double f0)
    {
        double period = SR / f0;
        int k = Math.Max(1, (int)Math.Round(TARGET_WINDOW_MS * SR / 1000.0 / period));
        return k * period;
    }

    public void Process(float[] buf, int offset, int count)
    {
        double inc = (1.0 - ratio);
        bool noShift = semitones == 0f;
        for (int i = 0; i < count; i++)
        {
            ring[(int)(t & MASK)] = buf[offset + i];

            float y;
            if (noShift)
            {
                y = (float)Read(t - W * 0.5);
            }
            else
            {
                phase += inc / W;
                phase -= Math.Floor(phase);
                double p2 = phase + 0.5; p2 -= Math.Floor(p2);
                double s1 = Math.Sin(Math.PI * phase), s2 = Math.Sin(Math.PI * p2);
                y = (float)(Read(t - W * phase) * s1 * s1 + Read(t - W * p2) * s2 * s2);
            }
            buf[offset + i] = y;

            t++;
            if (t % HOP == 0)            // 10ms 프레임 끝: 음높이 재고 다음 프레임 창 길이 결정
            {
                double f0 = t >= NEED ? Yin() : 0.0;
                if (f0 >= F0_MIN && f0 <= F0_MAX)
                {
                    cur = WindowForF0(f0);
                    F0Frame?.Invoke((float)f0);
                }
                W = cur;
            }
        }
    }

    // x[pos] 선형 보간 (pos 는 현재 샘플 이하, 음수 위치는 0)
    double Read(double pos)
    {
        double fl = Math.Floor(pos);
        long i0 = (long)fl;
        double frac = pos - fl;
        double a = i0 >= 0 ? ring[(int)(i0 & MASK)] : 0.0;
        if (frac == 0.0) return a;
        double b = i0 + 1 >= 0 ? ring[(int)((i0 + 1) & MASK)] : 0.0;
        return a * (1.0 - frac) + b * frac;
    }

    // 최근 NEED 샘플로 YIN. 유성음이면 Hz, 아니면 0
    double Yin()
    {
        long start = t - NEED;
        for (int j = 0; j < NEED; j++) seg[j] = ring[(int)((start + j) & MASK)];
        int fl = YIN_FRAME, L = NEED;
        double e = 0;
        for (int j = L - fl; j < L; j++) e += seg[j] * seg[j];
        if (Math.Sqrt(e / fl) < 0.01) return 0.0;

        d[0] = 0;
        for (int tau = 1; tau <= TMAX; tau++)
        {
            double s = 0;
            int a0 = L - fl, b0 = L - fl - tau;
            for (int j = 0; j < fl; j++)
            {
                double diff = seg[a0 + j] - seg[b0 + j];
                s += diff * diff;
            }
            d[tau] = s;
        }
        double cum = 0;
        for (int tau = 1; tau <= TMAX; tau++)
        {
            cum += d[tau];
            cmnd[tau - 1] = d[tau] * tau / Math.Max(cum, 1e-12);
        }
        int found = -1;
        for (int k = TMIN - 1; k < TMAX; k++)
            if (cmnd[k] < YIN_THRESHOLD) { found = k - (TMIN - 1); break; }
        if (found < 0) return 0.0;
        int tauSel = found + TMIN;
        while (tauSel < TMAX && cmnd[tauSel] < cmnd[tauSel - 1]) tauSel++;
        return (double)SR / tauSel;
    }
}
