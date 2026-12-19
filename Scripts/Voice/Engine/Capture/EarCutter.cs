using System;

namespace CTT.Voice
{
    /// <summary>
    /// 11/30: 봇 귀용 — 한 번의 송신 안에서 "이 사람 말이 방금 끝났다"를 소리 크기로 찾는다.
    ///
    /// 왜: 가까이 말은 마이크가 '조용해졌다'(말/쉼 판단)고 볼 때까지 한 덩어리로 모았다가 봇에게 넘긴다.
    ///   같은 방에서 여럿이 얘기하거나 스피커 소리가 마이크로 들어가면 그 판단이 계속 '말하는 중'이라
    ///   빌드 시험에서 한 덩어리가 5~43초가 됐다 ("4번, 4번, 야 4번 왜 이렇게 응답 느리지…" = 21.7초 → 봇은 21초 뒤에야 처음 "4번"을 들음).
    /// 지금: 최근 말소리 크기(봉우리, 3초 반감)를 따라가다가, 그 30% 아래로 떨어진 채 0.44초가 지나면 "말 끝"으로 본다.
    ///   내 입은 마이크 바로 앞이라 주변 사람 말·게임 소리보다 훨씬 크다(로그: 내 말 0.35~1.0, 주변 0.03~0.25) → 주변이 시끄러워도 내 말이 끝난 것을 안다.
    ///   말을 버리지는 않는다 — 덩어리를 어디서 끊을지만 정한다 (조용한 방에서는 예전과 같은 결과가 조금 더 빨리 나온다).
    /// 메인 스레드, 할당 없음.
    /// </summary>
    public sealed class EarCutter
    {
        /// <summary>최근 말소리 크기의 이 비율 아래면 조용한 것으로 본다</summary>
        public float Rel = 0.3f;
        /// <summary>조용한 프레임(20ms)이 이만큼 이어지면 말이 끝난 것</summary>
        public int QuietFrames = 22;
        /// <summary>큰 소리가 이만큼은 있었던 덩어리만 끊는다 (0.1초)</summary>
        public int MinLoudFrames = 5;
        public float MinRms = 0.004f;

        readonly float _decay;
        float _lvl, _peak;
        int _quiet, _loud, _run;

        public float Peak { get { return _peak; } }
        public int LoudFrames { get { return _loud; } }
        public int QuietRun { get { return _quiet; } }

        public EarCutter(int frameMs = 20, float halfLifeSec = 3f)
        {
            _decay = (float)Math.Pow(0.5, frameMs / 1000.0 / Math.Max(0.1f, halfLifeSec));
        }

        /// <summary>새 덩어리 시작 (최근 말소리 크기는 이어 간다)</summary>
        public void Begin() { _quiet = 0; _loud = 0; }

        /// <summary>프레임 하나. voiced = 말/쉼 판단이 '말'인가 (모르면 true). 돌려주는 값 = 이 프레임이 말소리 크기인가</summary>
        public bool Push(float rms, bool voiced = true)
        {
            _lvl += (rms - _lvl) * 0.5f;                       // 40ms 쯤으로 고르게 (딸깍 소리 하나에 안 흔들리게)
            if (voiced && _lvl > _peak) _peak += (_lvl - _peak) * 0.5f;
            else _peak *= _decay;
            bool loud = voiced && _lvl >= Math.Max(MinRms, _peak * Rel);
            _run = loud ? _run + 1 : 0;
            if (_run >= 2) { _quiet = 0; _loud++; return true; }   // 2프레임 연속이어야 말소리로 친다
            _quiet++;
            return false;
        }

        /// <summary>지금 끊어서 넘길 때인가</summary>
        public bool ShouldCut { get { return _loud >= MinLoudFrames && _quiet >= QuietFrames; } }

        public static float Rms(float[] a, int n)
        {
            double s = 0;
            for (int i = 0; i < n; i++) s += a[i] * a[i];
            return n > 0 ? (float)Math.Sqrt(s / n) : 0f;
        }

        /// <summary>덩어리에서 가장 큰 말소리 크기 (0.1초 평균의 최댓값 — 딸깍 소리 하나는 묻힌다)</summary>
        public static float TopLevel(float[] pcm, int sampleRate)
        {
            int fs = Math.Max(1, sampleRate / 50), n = pcm.Length / fs;
            if (n == 0) return Rms(pcm, pcm.Length);
            float top = 0f; double win = 0; var q = new float[5]; int qi = 0, qn = 0;
            for (int i = 0; i < n; i++)
            {
                double s = 0; int o = i * fs;
                for (int k = 0; k < fs; k++) s += pcm[o + k] * pcm[o + k];
                float r = (float)Math.Sqrt(s / fs);
                if (qn == q.Length) win -= q[qi]; else qn++;
                q[qi] = r; win += r; qi = (qi + 1) % q.Length;
                if (qn == q.Length) top = Math.Max(top, (float)(win / qn));
            }
            return qn < q.Length ? (float)(win / Math.Max(1, qn)) : top;
        }

        /// <summary>
        /// 덩어리 앞에 길게 붙은 작은 소리(주변 사람 말·게임 소리)를 잘라 낸다 — 송신은 주변 소리에 먼저 열리고 내 말은 그 뒤에 나오는 경우.
        /// 가장 큰 말소리의 rel 배를 처음 넘는 곳이 minLeadSec 보다 뒤에 있을 때만, 그 앞 keepSec 부터 남긴다.
        /// </summary>
        public static float[] TrimLead(float[] pcm, int sampleRate, float rel = 0.4f, float minLeadSec = 1.5f, float keepSec = 0.4f)
        {
            int fs = Math.Max(1, sampleRate / 50), n = pcm.Length / fs;
            if (n < 20) return pcm;
            float thr = TopLevel(pcm, sampleRate) * rel;
            if (thr < 1e-4f) return pcm;
            // 0.1초 평균이 기준을 처음 넘는 곳 (TopLevel 과 같은 잣대 — 20ms 한 장으로 보면 주변 말의 봉우리 하나에도 걸린다)
            int first = -1; double win = 0; var q = new float[5]; int qi = 0, qn = 0;
            for (int i = 0; i < n; i++)
            {
                double s = 0; int o = i * fs;
                for (int k = 0; k < fs; k++) s += pcm[o + k] * pcm[o + k];
                float r = (float)Math.Sqrt(s / fs);
                if (qn == q.Length) win -= q[qi]; else qn++;
                q[qi] = r; win += r; qi = (qi + 1) % q.Length;
                if (qn == q.Length && win / qn >= thr) { first = Math.Max(0, i - (q.Length - 1)); break; }
            }
            if (first < 0) return pcm;
            int lead = first * fs;
            if (lead < (int)(minLeadSec * sampleRate)) return pcm;
            int from = Math.Max(0, lead - (int)(keepSec * sampleRate));
            var o2 = new float[pcm.Length - from];
            Array.Copy(pcm, from, o2, 0, o2.Length);
            return o2;
        }
    }
}
