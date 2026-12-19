using System;
using System.Diagnostics;
using Unity.InferenceEngine;

namespace CTT.Voice
{
    /// <summary>
    /// LLVC 실시간 보이스 체인저 (Unity Sentis). 16kHz 연속 음성을 같은 길이로 바꿔서 돌려준다 (고정 지연).
    /// 두 가지 ONNX 형식을 자동으로 알아본다.
    ///  A) export_onnx.py (우리 것): audio(1,1,C+32) + enc_buf/dec_buf/out_buf/pre_ctx → out_audio(1,1,C) + *_out
    ///     입력에 앞 문맥 32샘플을 직접 붙여 넣는다. 첫 조각 앞에 16샘플 무음.
    ///  B) 팀원 형식 (VoiceMasks/*.onnx): audio(1,1,416) + in_ctx/conv_ctx/enc_buf/dec_buf/out_buf → out(1,1,416) + *_next
    ///     앞 문맥(in_ctx)을 모델이 상태로 들고 있어서 416샘플씩 그대로 넣으면 된다.
    /// 20ms(320샘플) 프레임과 조각 길이(416)가 달라서 입·출력 버퍼로 맞춘다. 메인 스레드 전용 (Sentis Worker).
    /// </summary>
    public sealed class LlvcStreamer : IDisposable
    {
        const int L = 16;
        static readonly string[] StateInA = { "enc_buf", "dec_buf", "out_buf", "pre_ctx" };
        static readonly string[] StateOutA = { "enc_buf_out", "dec_buf_out", "out_buf_out", "pre_ctx_out" };
        static readonly string[] StateInB = { "in_ctx", "conv_ctx", "enc_buf", "dec_buf", "out_buf" };
        static readonly string[] StateOutB = { "in_ctx_next", "conv_ctx_next", "enc_buf_next", "dec_buf_next", "out_buf_next" };

        public int ChunkSamples { get; }
        public int InputSamples { get; }
        /// <summary>입력 대비 출력 지연 (샘플)</summary>
        public int LatencySamples { get; }
        public BackendType Backend { get; }
        /// <summary>"A(export_onnx)" 또는 "B(VoiceMasks)"</summary>
        public string Format { get; }
        public float LastStepMs { get; private set; }
        public float AvgStepMs { get; private set; }
        public long Steps { get; private set; }

        readonly string[] _stateIn, _stateOut;
        readonly string _outName;
        readonly int _startFill;
        readonly Worker _w;
        readonly Tensor<float> _audio;
        readonly TensorShape[] _stateShapes;
        readonly Tensor[] _state;
        readonly float[] _inArr;
        readonly float[] _in;
        int _inCount;
        readonly float[] _out;
        int _outCount;

        public LlvcStreamer(ModelAsset asset, BackendType backend = BackendType.CPU, int frameSamples = 320)
        {
            var model = ModelLoader.Load(asset);
            Backend = backend;

            bool b = false;
            foreach (var inp in model.inputs) if (inp.name == "in_ctx") b = true;
            _stateIn = b ? StateInB : StateInA;
            _stateOut = b ? StateOutB : StateOutA;
            _outName = b ? "out" : "out_audio";
            Format = b ? "B(VoiceMasks)" : "A(export_onnx)";
            _stateShapes = new TensorShape[_stateIn.Length];
            _state = new Tensor[_stateIn.Length];

            TensorShape audioShape = default;
            foreach (var inp in model.inputs)
            {
                var s = inp.shape.ToTensorShape();
                if (inp.name == "audio") audioShape = s;
                for (int i = 0; i < _stateIn.Length; i++) if (inp.name == _stateIn[i]) _stateShapes[i] = s;
            }
            InputSamples = audioShape[2];
            ChunkSamples = b ? InputSamples : InputSamples - 2 * L;
            _startFill = b ? 0 : L;
            LatencySamples = MinPriming(ChunkSamples, InputSamples, frameSamples, _startFill);

            _w = new Worker(model, backend);
            _audio = new Tensor<float>(audioShape, new float[audioShape.length]);
            _inArr = new float[InputSamples];
            _in = new float[InputSamples + frameSamples * 4];
            _out = new float[ChunkSamples * 4 + LatencySamples + frameSamples * 4];
            Reset();
        }

        /// <summary>상태 초기화 (송신 시작·목소리 교체 때). 이전 말의 꼬리가 다음 말에 섞이지 않게</summary>
        public void Reset()
        {
            for (int i = 0; i < _state.Length; i++)
            {
                _state[i]?.Dispose();
                _state[i] = new Tensor<float>(_stateShapes[i], new float[_stateShapes[i].length]);
            }
            Array.Clear(_in, 0, _in.Length);
            _inCount = _startFill;
            Array.Clear(_out, 0, _out.Length);
            _outCount = LatencySamples;                     // 출력이 모자라지 않게 미리 채워 둔 무음 = 고정 지연
        }

        /// <summary>frame 을 제자리에서 변환된 소리로 바꾼다 (n 샘플, 16kHz)</summary>
        public void Process(float[] frame, int n)
        {
            Array.Copy(frame, 0, _in, _inCount, n);
            _inCount += n;
            while (_inCount >= InputSamples)
            {
                Array.Copy(_in, 0, _inArr, 0, InputSamples);
                Step();
                Array.Copy(_in, ChunkSamples, _in, 0, _inCount - ChunkSamples); // A 형식은 뒤 32샘플이 다음 문맥으로 남음
                _inCount -= ChunkSamples;
            }
            if (_outCount >= n)
            {
                Array.Copy(_out, 0, frame, 0, n);
                Array.Copy(_out, n, _out, 0, _outCount - n);
                _outCount -= n;
            }
            else Array.Clear(frame, 0, n);                  // 이론상 안 생김 (LatencySamples 로 막음)
        }

        void Step()
        {
            long t0 = Stopwatch.GetTimestamp();
            _audio.Upload(_inArr);
            _w.SetInput("audio", _audio);
            for (int i = 0; i < _state.Length; i++) _w.SetInput(_stateIn[i], _state[i]);
            _w.Schedule();
            for (int i = 0; i < _state.Length; i++) _w.CopyOutput(_stateOut[i], ref _state[i]);
            var o = _w.PeekOutput(_outName) as Tensor<float>;
            float[] y = o.DownloadToArray();
            int m = Math.Min(y.Length, ChunkSamples);
            Array.Copy(y, 0, _out, _outCount, m);
            _outCount += m;

            LastStepMs = (float)((Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency);
            Steps++;
            AvgStepMs = Steps == 1 ? LastStepMs : AvgStepMs + (LastStepMs - AvgStepMs) * 0.05f;
        }

        /// <summary>320샘플 프레임으로 넣었을 때 출력이 끊기지 않는 최소 선행 무음</summary>
        static int MinPriming(int chunk, int inLen, int frame, int startFill)
        {
            for (int p = 0; p <= chunk * 3; p += 16)
            {
                int inc = startFill, outc = p; bool ok = true;
                for (int f = 0; f < 4000 && ok; f++)
                {
                    inc += frame;
                    while (inc >= inLen) { inc -= chunk; outc += chunk; }
                    if (outc < frame) ok = false; else outc -= frame;
                }
                if (ok) return p;
            }
            return chunk * 3;
        }

        public void Dispose()
        {
            _w?.Dispose();
            _audio?.Dispose();
            for (int i = 0; i < _state.Length; i++) _state[i]?.Dispose();
        }
    }
}
