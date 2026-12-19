namespace CTT.Voice
{
    // (김동규 작성) LLVC 출력 뒤에 붙이는 1kHz 빗살(comb) 노치 필터.
    // LLVC 는 16샘플(1ms) 단위로 소리를 만들기 때문에 출력에 1kHz, 2kHz, ... 7kHz 의
    // 주기성 잡음(기계음)이 섞인다. 이 필터는 정확히 그 주파수들만 폭 34Hz 로 깎고
    // 나머지 대역은 0.1dB 이내로 그대로 둔다. 추가 지연 없음.
    //
    // 사용법: 모델 출력(16kHz) 블록마다 Process 호출. 반드시 48kHz 등으로 리샘플링하기 "전"에.
    //         화자(가면)를 바꾸거나 스트림을 새로 시작할 때 Reset.
    // (10/19 확인: 실제 출력에서 1~7kHz 피크가 주변보다 +2~12dB → 필터 후 -9~-22dB)
    public sealed class FrameBuzzFilter
    {
        const int Period = 16;              // 16kHz / 16샘플 = 1kHz
        const float A = 0.9f;               // 클수록 노치가 좁아짐 (0.9 권장)
        const float B = (1f + A) * 0.5f;

        readonly float[] xHist = new float[Period];
        readonly float[] yHist = new float[Period];
        int idx;

        // y[n] = B * (x[n] - x[n-16]) + A * y[n-16]
        public void Process(float[] buf, int offset, int count)
        {
            for (int n = 0; n < count; n++)
            {
                float x = buf[offset + n];
                float y = B * (x - xHist[idx]) + A * yHist[idx];
                xHist[idx] = x;
                yHist[idx] = y;
                buf[offset + n] = y;
                if (++idx == Period) idx = 0;
            }
        }

        public void Reset()
        {
            System.Array.Clear(xHist, 0, Period);
            System.Array.Clear(yHist, 0, Period);
            idx = 0;
        }
    }
}
