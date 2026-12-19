// Beatrice 2 소리 합성 (ONNX 신경망 출력 -> 24kHz 소리). 유니티 의존성 없음 (순수 C#).
//
// 프레임(10ms)마다 ONNX 가 주는 값:
//   ir[512]  : 펄스 하나의 모양 (앞 257 = log 크기, 뒤 255 = 위상)
//   ap[240]  : 잡음 스펙트럼 크기 (1~240번 주파수)
//   pf[512]  : 후처리 필터 (512탭)
//   f0       : 출력 음높이 Hz (반음 이동 적용됨)
// 처리:
//   1) 위상을 f0 로 증가시키다 1 을 넘는 곳마다 펄스(ir 을 소수 지연 + irfft + 창) 를 더함 (주기 성분)
//   2) 균일 잡음 480샘플 창의 스펙트럼 x ap -> irfft -> 해닝 창 -> 겹쳐 더하기 (비주기 성분)
//   3) (주기 + 비주기) 240샘플 블록을 pf 로 768점 FFT 컨볼루션 -> 겹쳐 더하기 -> 240샘플 출력
// 학습 도구(Python)의 Vocoder.forward 와 같은 계산 (차이: 프레임 경계 1샘플의 위상 증가에 지금 프레임 f0 사용).
// Python 기준 구현 bdsp.py 와 결과가 같도록 확인됨.
using System;

public sealed class BeatriceDSP
{
    public const int Hop = 240, IrLen = 512, Nf = 768, NoiseN = 480;
    const int Bins = IrLen / 2 + 1;                 // 257

    readonly double[] win;                          // 학습된 ir_window [512]
    readonly double sr;
    readonly Func<double> rand;                     // [0,1) 균일 난수

    readonly MixedRadixFFT fft512 = new MixedRadixFFT(IrLen);
    readonly MixedRadixFFT fft480 = new MixedRadixFFT(NoiseN);
    readonly MixedRadixFFT fft768 = new MixedRadixFFT(Nf);
    readonly double[] hann = new double[NoiseN];
    readonly double[] amp = new double[Bins], ph = new double[Bins];
    readonly double[] baseR = new double[Bins], baseI = new double[Bins];     // amp * e^{i ph} (프레임마다)

    double phase;                                   // 이번 블록 첫 샘플의 위상 [0,1)
    readonly double[] per = new double[Hop + IrLen];
    readonly double[] excNext = new double[Hop];
    readonly double[] noiseTail = new double[Hop];
    readonly double[] outTail = new double[Nf - Hop];

    // 작업 버퍼
    readonly double[] re512 = new double[IrLen], im512 = new double[IrLen];
    readonly double[] re480 = new double[NoiseN], im480 = new double[NoiseN];
    readonly double[] reA = new double[Nf], imA = new double[Nf], reB = new double[Nf], imB = new double[Nf];
    readonly double[] blk = new double[Hop];

    public BeatriceDSP(float[] irWindow, int seed = 0, double sampleRate = 24000.0, Func<double> uniform = null)
    {
        if (irWindow == null || irWindow.Length != IrLen) throw new ArgumentException("ir_window 길이는 512");
        win = new double[IrLen];
        for (int i = 0; i < IrLen; i++) win[i] = irWindow[i];
        sr = sampleRate;
        if (uniform != null) rand = uniform;
        else { var r = new XorShift64Star(seed == 0 ? (ulong)DateTime.Now.Ticks : (ulong)seed); rand = r.NextDouble; }
        for (int i = 0; i < NoiseN; i++) hann[i] = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / NoiseN);
        Reset();
    }

    public void Reset()
    {
        phase = rand();
        Array.Clear(per, 0, per.Length);
        for (int i = 0; i < Hop; i++) excNext[i] = rand() - 0.5;
        Array.Clear(noiseTail, 0, Hop);
        Array.Clear(outTail, 0, outTail.Length);
    }

    /// 프레임 하나 처리. ir/ap/pf 는 src 배열의 [offset + c*stride] 에서 읽음 (ONNX 출력 [1, C, B] 를 그대로 쓰기 위해).
    /// output[outOffset .. +240) 에 24kHz 소리를 씀.
    public void ProcessFrame(float[] irArr, float[] apArr, float[] pfArr, int frame, int stride, float f0,
                             float[] output, int outOffset)
    {
        // ---- 1) 주기 성분
        for (int b = 0; b < Bins; b++) amp[b] = Math.Exp(irArr[b * stride + frame]);
        ph[0] = 0; ph[Bins - 1] = 0;
        for (int b = 1; b < Bins - 1; b++) ph[b] = irArr[(Bins + b - 1) * stride + frame];
        for (int b = 1; b < Bins; b += 2) ph[b] += Math.PI;
        for (int b = 0; b < Bins; b++) { baseR[b] = amp[b] * Math.Cos(ph[b]); baseI[b] = amp[b] * Math.Sin(ph[b]); }

        double inc = f0 / sr, p = phase;
        for (int j = 0; j < Hop; j++)
        {
            double q = p + inc;
            if (q >= 1.0)
            {
                q -= 1.0;
                double numer = 1.0 - p;
                double frac = numer / (numer + q);
                AddPulse(frac, j);
            }
            p = q;
        }
        phase = p;

        // ---- 2) 비주기 성분: 프레임 k 는 잡음 [240k, 240k+480)
        for (int i = 0; i < Hop; i++) { re480[i] = excNext[i]; im480[i] = 0; }
        for (int i = 0; i < Hop; i++) { double e = rand() - 0.5; excNext[i] = e; re480[Hop + i] = e; im480[Hop + i] = 0; }
        fft480.Forward(re480, im480);
        re480[0] = 0; im480[0] = 0;
        for (int b = 1; b <= Hop; b++)
        {
            double a = apArr[(b - 1) * stride + frame];
            re480[b] *= a; im480[b] *= a;
        }
        MixedRadixFFT.InverseReal(fft480, re480, im480, Hop + 1);          // re480 = irfft (길이 480)
        for (int i = 0; i < Hop; i++)
        {
            blk[i] = per[i] + noiseTail[i] + re480[i] * hann[i];
            noiseTail[i] = re480[Hop + i] * hann[Hop + i];
        }
        Array.Copy(per, Hop, per, 0, per.Length - Hop);
        Array.Clear(per, per.Length - Hop, Hop);

        // ---- 3) 후처리 필터: rfft(blk,768) * rfft(pf,768) -> irfft
        for (int i = 0; i < Nf; i++) { reA[i] = i < Hop ? blk[i] : 0; imA[i] = 0; reB[i] = i < IrLen ? pfArr[i * stride + frame] : 0; imB[i] = 0; }
        fft768.Forward(reA, imA);
        fft768.Forward(reB, imB);
        for (int b = 0; b <= Nf / 2; b++)
        {
            double r = reA[b] * reB[b] - imA[b] * imB[b];
            double i = reA[b] * imB[b] + imA[b] * reB[b];
            reA[b] = r; imA[b] = i;
        }
        MixedRadixFFT.InverseReal(fft768, reA, imA, Nf / 2 + 1);
        for (int i = 0; i < Hop; i++) output[outOffset + i] = (float)(reA[i] + outTail[i]);
        for (int i = 0; i < Nf - Hop; i++)
            outTail[i] = reA[Hop + i] + (Hop + i < Nf - Hop ? outTail[Hop + i] : 0.0);
    }

    void AddPulse(double frac, int pos)
    {
        double k = -2 * Math.PI / IrLen * frac;
        double cr = Math.Cos(k), ci = Math.Sin(k), rr = 1.0, ri = 0.0;      // e^{i k b} 를 곱해 가며
        for (int b = 0; b < Bins; b++)
        {
            re512[b] = baseR[b] * rr - baseI[b] * ri;
            im512[b] = baseR[b] * ri + baseI[b] * rr;
            double nr = rr * cr - ri * ci;
            ri = rr * ci + ri * cr; rr = nr;
        }
        MixedRadixFFT.InverseReal(fft512, re512, im512, Bins);
        for (int i = 0; i < IrLen; i++) per[pos + i] += re512[i] * win[i];
    }
}

/// 혼합 기수(2,3,4,5) 복소 FFT. 크기 고정, 할당 없음. 정규화 없음 (역변환은 InverseReal 에서 1/n).
/// 11/24 (게임 쪽에서 수정): 계산 결과는 그대로 두고 속도만 올림 — 재귀 대신 자리 바꿈 표 + 단계별 반복,
/// 기수 2·3·4 는 전용 나비 연산 (곱셈 없는 작은 DFT). 예전 구현은 블록(40ms)당 소리 합성에 약 8ms 가 걸렸다.
public sealed class MixedRadixFFT
{
    public readonly int N;
    readonly int[] factors;
    readonly double[] wr, wi;                      // exp(-2πi j/N)
    readonly double[] bufR, bufI;
    readonly int[] perm;                           // perm[i] = 자리 i 에 올 입력 번호
    readonly double[] tR = new double[8], tI = new double[8], sR = new double[8], sI = new double[8];
    readonly double[][] dR, dI;                    // 기수 5 이상용: 단계별 W_p^{r q} [r*p + q]
    const double Sin60 = 0.86602540378443864676;   // √3/2

    public MixedRadixFFT(int n)
    {
        N = n;
        var f = new System.Collections.Generic.List<int>();
        int m = n;
        foreach (int p in new[] { 4, 2, 3, 5 })
            while (m % p == 0) { f.Add(p); m /= p; }
        if (m != 1) throw new ArgumentException("FFT 크기는 2,3,5 의 곱이어야 함: " + n);
        factors = f.ToArray();
        wr = new double[n]; wi = new double[n];
        for (int j = 0; j < n; j++) { wr[j] = Math.Cos(2 * Math.PI * j / n); wi[j] = -Math.Sin(2 * Math.PI * j / n); }
        bufR = new double[n]; bufI = new double[n];

        // 입력 번호 t = d0 + f0*(d1 + f1*(d2 + ...)) 는 자리 d0*(N/f0) + d1*(N/(f0 f1)) + ... 로 간다
        perm = new int[n];
        for (int t = 0; t < n; t++)
        {
            int rest = t, pos = 0, block = n;
            for (int l = 0; l < factors.Length; l++)
            {
                block /= factors[l];
                pos += (rest % factors[l]) * block;
                rest /= factors[l];
            }
            perm[pos] = t;
        }

        int L = factors.Length;
        dR = new double[L][]; dI = new double[L][];
        for (int l = 0; l < L; l++)
        {
            int p = factors[l];
            if (p <= 4) continue;
            dR[l] = new double[p * p]; dI[l] = new double[p * p];
            for (int r = 0; r < p; r++)
                for (int q = 0; q < p; q++) { int w = (r * q * (n / p)) % n; dR[l][r * p + q] = wr[w]; dI[l][r * p + q] = wi[w]; }
        }
    }

    /// 제자리 정방향 FFT (X[k] = sum x[t] e^{-2πi kt/N})
    public void Forward(double[] re, double[] im)
    {
        double[] xr = bufR, xi = bufI;
        for (int i = 0; i < N; i++) { int s = perm[i]; xr[i] = re[s]; xi[i] = im[s]; }

        // 가장 안쪽 단계부터: 길이 len 인 묶음마다, 길이 m 인 부분 DFT p 개를 합친다
        int len = 1;
        for (int l = factors.Length - 1; l >= 0; l--)
        {
            int p = factors[l], m = len;
            len *= p;
            int tw = N / len;
            for (int b = 0; b < N; b += len)
            {
                if (p == 4) Radix4(xr, xi, b, m, tw);
                else if (p == 2) Radix2(xr, xi, b, m, tw);
                else if (p == 3) Radix3(xr, xi, b, m, tw);
                else Generic(xr, xi, b, m, tw, p, dR[l], dI[l]);
            }
        }
        Array.Copy(xr, re, N); Array.Copy(xi, im, N);
    }

    void Radix2(double[] xr, double[] xi, int b, int m, int tw)
    {
        for (int k = 0; k < m; k++)
        {
            int i0 = b + k, i1 = i0 + m;
            double cr = wr[k * tw], ci = wi[k * tw];
            double br = xr[i1] * cr - xi[i1] * ci, bi = xr[i1] * ci + xi[i1] * cr;
            double ar = xr[i0], ai = xi[i0];
            xr[i0] = ar + br; xi[i0] = ai + bi;
            xr[i1] = ar - br; xi[i1] = ai - bi;
        }
    }

    void Radix3(double[] xr, double[] xi, int b, int m, int tw)
    {
        for (int k = 0; k < m; k++)
        {
            int i0 = b + k, i1 = i0 + m, i2 = i1 + m;
            double c1r = wr[k * tw], c1i = wi[k * tw], c2r = wr[2 * k * tw], c2i = wi[2 * k * tw];
            double t1r = xr[i1] * c1r - xi[i1] * c1i, t1i = xr[i1] * c1i + xi[i1] * c1r;
            double t2r = xr[i2] * c2r - xi[i2] * c2i, t2i = xr[i2] * c2i + xi[i2] * c2r;
            double t0r = xr[i0], t0i = xi[i0];
            double sr = t1r + t2r, si = t1i + t2i, dr = t1r - t2r, di = t1i - t2i;
            // X1 = t0 - s/2 - i(√3/2) d,  X2 = t0 - s/2 + i(√3/2) d
            double hr = t0r - 0.5 * sr, hi = t0i - 0.5 * si;
            double er = Sin60 * di, ei = -Sin60 * dr;        // -i(√3/2) d
            xr[i0] = t0r + sr; xi[i0] = t0i + si;
            xr[i1] = hr + er; xi[i1] = hi + ei;
            xr[i2] = hr - er; xi[i2] = hi - ei;
        }
    }

    void Radix4(double[] xr, double[] xi, int b, int m, int tw)
    {
        for (int k = 0; k < m; k++)
        {
            int i0 = b + k, i1 = i0 + m, i2 = i1 + m, i3 = i2 + m;
            int w1 = k * tw, w2 = 2 * w1, w3 = 3 * w1;
            double t0r = xr[i0], t0i = xi[i0];
            double t1r = xr[i1] * wr[w1] - xi[i1] * wi[w1], t1i = xr[i1] * wi[w1] + xi[i1] * wr[w1];
            double t2r = xr[i2] * wr[w2] - xi[i2] * wi[w2], t2i = xr[i2] * wi[w2] + xi[i2] * wr[w2];
            double t3r = xr[i3] * wr[w3] - xi[i3] * wi[w3], t3i = xr[i3] * wi[w3] + xi[i3] * wr[w3];
            double ar = t0r + t2r, ai = t0i + t2i, br = t0r - t2r, bi = t0i - t2i;
            double cr = t1r + t3r, ci = t1i + t3i, dr = t1r - t3r, di = t1i - t3i;
            // X0 = a + c, X2 = a - c, X1 = b - i d, X3 = b + i d
            xr[i0] = ar + cr; xi[i0] = ai + ci;
            xr[i1] = br + di; xi[i1] = bi - dr;
            xr[i2] = ar - cr; xi[i2] = ai - ci;
            xr[i3] = br - di; xi[i3] = bi + dr;
        }
    }

    void Generic(double[] xr, double[] xi, int b, int m, int tw, int p, double[] DR, double[] DI)
    {
        for (int k = 0; k < m; k++)
        {
            for (int r = 0; r < p; r++)
            {
                int idx = b + r * m + k, w = r * k * tw;
                tR[r] = xr[idx] * wr[w] - xi[idx] * wi[w];
                tI[r] = xr[idx] * wi[w] + xi[idx] * wr[w];
            }
            for (int q = 0; q < p; q++)
            {
                double ar = 0, ai = 0;
                for (int r = 0; r < p; r++)
                {
                    double cr = DR[r * p + q], ci = DI[r * p + q];
                    ar += tR[r] * cr - tI[r] * ci;
                    ai += tR[r] * ci + tI[r] * cr;
                }
                sR[q] = ar; sI[q] = ai;
            }
            for (int q = 0; q < p; q++) { xr[b + k + m * q] = sR[q]; xi[b + k + m * q] = sI[q]; }
        }
    }

    /// 실수 역변환: re/im 의 앞 nb(=N/2+1) 개 스펙트럼 -> re[0..N) 에 실수 신호 (numpy irfft 와 같음)
    public static void InverseReal(MixedRadixFFT f, double[] re, double[] im, int nb)
    {
        int n = f.N;
        // 켤레 대칭으로 채우고, 켤레 -> 정방향 FFT -> 켤레 = 역변환
        im[0] = 0;
        if (n % 2 == 0) im[n / 2] = 0;
        for (int k = 1; k < nb; k++)
        {
            int j = n - k;
            if (j >= nb) { re[j] = re[k]; im[j] = -im[k]; }
        }
        for (int k = 0; k < n; k++) im[k] = -im[k];
        f.Forward(re, im);
        double s = 1.0 / n;
        for (int k = 0; k < n; k++) re[k] *= s;
    }
}

/// 작은 난수기 (Python 참고 구현과 같은 수열). 0 이 아닌 시드.
public sealed class XorShift64Star
{
    ulong s;
    public XorShift64Star(ulong seed) { s = seed == 0 ? 0x9E3779B97F4A7C15UL : seed; }
    public double NextDouble()
    {
        s ^= s >> 12; s ^= s << 25; s ^= s >> 27;
        ulong r = s * 0x2545F4914F6CDD1DUL;
        return (r >> 11) * (1.0 / 9007199254740992.0);
    }
}
