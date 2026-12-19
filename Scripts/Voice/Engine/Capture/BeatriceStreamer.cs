using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace CTT.Voice
{
    /// <summary>
    /// Beatrice 2 실시간 보이스 체인저. 16kHz 연속 음성을 같은 길이로 바꿔서 돌려준다 (고정 지연) — LlvcStreamer 와 같은 쓰임새.
    ///
    ///   16kHz 프레임 → 40ms 블록(640샘플) → Beatrice ONNX (상태 이어받기, 반음 이동은 모델 입력)
    ///   → BeatriceDSP (펄스 + 잡음 + 후처리 필터, 24kHz) → 24k→16k → 출력 대기열
    ///
    /// 계산은 전부 전용 작업 스레드에서 onnxruntime 으로 한다 (Assets/Plugins/OnnxRuntime).
    ///   11/24: Unity Inference Engine 으로는 40ms 블록 하나에 40ms 가 걸리고(층 1,738개, 그중 26ms 가 메인 스레드) 소리가 전부 버려져 무음이 됐다.
    ///   onnxruntime 은 팀원이 잰 기준(블록당 약 16ms, 1스레드)이고 메인 스레드를 쓰지 않는다.
    /// 팀원이 준 BeatriceVoiceChanger.cs 와 계산은 같고, 다른 점은
    ///   · 마이크·스피커를 직접 잡지 않는다 (VoiceSystem 의 16kHz 프레임 경로 안에서 돈다 → 릴레이·게이트·무전 규칙 그대로)
    ///   · 사용자 음높이를 못 쟀을 때도 소리를 막지 않는다 (추정값으로 시작해서, 말하는 동안 재서 맞춘다)
    /// Process 는 메인 스레드에서 부른다.
    /// </summary>
    public sealed class BeatriceStreamer : IDisposable
    {
        [Serializable]
        class Config
        {
            public string name;
            public int block_frames, in_block_samples, out_block_samples, latency_ms;
            public float target_f0;
            public float[] ir_window;
            public string[] state_names;
            public int[] state_ranks;
            public int[] state_dims;
            public float[] state_fill;   // 상태 시작값 (v2 모델: 주의 캐시 유효표시 kb = -1e9). 없으면 0
        }

        static readonly string[] OutNames = { "ir", "ap", "pf", "f0", "f0_in", "unvoiced" };
        const int CalibFirstFrames = 50;    // 유성음 0.5초를 모으면 첫 보정
        const int CalibFullFrames = 200;    // 2초까지는 계속 다듬고 그 뒤로는 고정 (목소리가 도중에 바뀌지 않게)
        // 계산이 이만큼 밀리면 오래된 입력을 버린다. 11/25: 3 → 8 — 계산은 평균 11ms/40ms 로 충분한데, 봇 받아쓰기(Whisper)가 CPU 를 잠깐 다 쓰는 동안
        // 120ms 넘게 밀려서 블록이 버려지고(=소리 구멍) Beatrice 를 포기하던 문제. 밀린 만큼 늦게 나온 소리는 _debt 로 버려 지연은 그대로다
        //   11/26 병합: 팀원 새 모델은 블록이 20ms → 개수 대신 시간(320ms)으로 정한다 (40ms 모델 = 8블록, 20ms 모델 = 16블록)
        //   11/28: 320 → 1200 — 게임 화면이 잠깐 멈췄다 풀리면(판 시작 때 0.1~2초) 마이크 소리가 한꺼번에 들어와 320ms 를 넘겨서 버려졌다
        //   (계산은 블록 20ms 에 12ms 로 충분한데도). 넉넉히 받아 두고 계산해서 내보낸다
        const int MaxPendingMs = 1200;
        /// <summary>11/28 비교용: false 면 예전처럼 늦게 나온 소리를 버리고 입력도 320ms 까지만 받는다 (새로 만드는 변환기부터)</summary>
        public static bool Elastic = true;
        readonly bool _elastic;
        readonly int MaxPendingBlocks;
        // 11/28: 계산이 제때 안 끝난 만큼 늦게 나온 소리를 버리지 않고 그만큼 늦춰 이어 붙인다 (예전엔 버려서 말 중간이 통째로 빠졌다 — '나왔다 안 나왔다').
        //   늘어난 지연은 말을 쉴 때(조용한 소리) 건너뛰어 다시 줄인다. 이 폭을 넘으면 넘는 만큼만 예전처럼 버린다 (지연이 끝없이 늘지 않게)
        const int MaxStretchMs = 400;
        const float QuietRms = 0.008f;      // 이보다 작으면 쉬는 소리로 보고 늘어난 지연을 그만큼 건너뛴다
        int _stretch;                       // 원래 지연보다 더 늦게 나가는 샘플 수 (메인 스레드에서만 바꾸고 읽는다)
        // 최근에 밀린 만큼은 쉴 때도 남겨 둔다 (다음 멈춤도 구멍 없이 덮게 — 디스코드 같은 적응형 버퍼). 10초마다 반씩 줄고 최대 KeepMaxMs
        const int KeepMaxMs = 200;
        float _keep;
        /// <summary>계산이 밀려서 원래보다 더 늦게 나가는 샘플 수 (16kHz). 게이트·말끝 기다리기에 더한다</summary>
        public int StretchSamples { get { return _stretch; } }
        /// <summary>StretchSamples 의 최대값</summary>
        public int MaxStretchSamples { get { return 16 * MaxStretchMs; } }
        const float MinUserF0 = 70f, MaxUserF0 = 400f;   // 사람 말소리 음높이 범위 (전원 잡음 50·60Hz 는 뺀다)

        public string VoiceId { get; }
        public float TargetF0 { get; }
        /// <summary>출력 대기열이 만드는 지연 (16kHz 샘플)</summary>
        public int LatencySamples { get; }
        /// <summary>입력 대비 실제 소리 지연 (16kHz 샘플) = 대기열 + 모델의 앞보기(약 35ms). 게이트·말끝 기다리기는 이 값에 맞춘다</summary>
        public int TotalLatencySamples { get; }
        public int BlockMs { get; }
        /// <summary>지금 들어오는 소리가 말인가 (VoiceSystem 의 게이트 판정). 꺼져 있는 동안은 음높이를 재지 않는다</summary>
        public bool Listening { get { return _listening; } set { _listening = value; } }
        volatile bool _listening = true;

        /// <summary>모델을 다 불러와 변환을 시작했는가 (불러오는 동안은 무음)</summary>
        public bool Ready { get { return _ready; } }
        /// <summary>불러오기·계산 실패 사유 (정상이면 null). 실패하면 무음만 나오므로 부르는 쪽이 예전 방식으로 돌려야 한다</summary>
        public string Failed { get { return _failed; } }
        /// <summary>마이크에서 잰 사용자 음높이 (Hz). 아직 못 쟀으면 추정값</summary>
        public float UserF0 { get { return _userF0; } }
        public bool Calibrated { get { return _calibrated; } }
        public float Semitones { get { return _semitones; } }
        /// <summary>블록 하나가 들어가서 소리로 나오기까지 (ms) = 신경망 + 합성. 출력 대기 시간(latencyMs)이 이것 + 블록 40ms + 화면 프레임 간격을 덮어야 안 끊긴다</summary>
        public float LastBlockMs { get { return _lastBlockMs; } }
        public float AvgBlockMs { get { return _avgBlockMs; } }
        /// <summary>그중 소리 합성(BeatriceDSP) 시간 (ms)</summary>
        public float AvgSynthMs { get { return _avgSynthMs; } }
        /// <summary>그중 신경망(onnxruntime) 시간 (ms). 신경망과 합성은 서로 다른 스레드라, 둘 중 큰 쪽이 블록 길이(40ms)보다 작으면 밀리지 않는다</summary>
        public float AvgModelMs { get { return _avgModelMs; } }
        /// <summary>onnxruntime 계산 스레드 수 (새로 만드는 변환기부터 적용)</summary>
        public static int ModelThreads = 1;
        public long Blocks { get { return Interlocked.Read(ref _blocks); } }
        /// <summary>계산이 늦어 무음으로 메운 횟수 (계속 늘면 지연을 늘리거나 PC 가 느린 것)</summary>
        public int Underruns { get { return _underruns; } }
        public int DroppedBlocks { get { return _dropped; } }

        volatile bool _ready, _quit, _calibrated;
        volatile string _failed;
        volatile float _userF0, _semitones, _lastBlockMs, _avgBlockMs, _avgModelMs, _avgSynthMs;
        long _blocks;
        volatile int _underruns, _dropped;

        readonly Config _cfg;
        readonly int _frames, _inBlock, _outBlock;
        readonly float _extraSemitones;
        readonly byte[] _modelBytes;
        readonly Thread _thread, _synthThread;
        readonly AutoResetEvent _wake = new AutoResetEvent(false);

        // 메인 ↔ 작업 스레드 (gate 로 보호)
        readonly object _gate = new object();
        readonly float[] _in;               // 아직 모델에 안 들어간 16k 입력
        int _inCount;
        readonly float[] _out;              // 변환된 16k 출력 대기열
        int _outCount;
        int _debt;                          // 늦게 도착해 버려야 할 출력 샘플 (지연을 일정하게 유지)

        // 작업 스레드 전용
        InferenceSession _session;
        RunOptions _runOptions;
        string[] _inputNames, _outputNames;
        OrtValue[] _inputValues;            // [audio, pitch_shift, 상태…] — 상태는 직전 출력을 그대로 다음 입력으로
        readonly float[] _block, _shiftArr = new float[1], _out24, _out16;
        float[] _f0In, _unv;
        readonly BeatriceDSP _dsp;
        readonly Resampler _down;           // 24k → 16k
        readonly List<float> _f0s = new List<float>(CalibFullFrames + 8);

        /// <param name="modelBytes">.onnx 파일 내용 (TextAsset.bytes)</param>
        /// <param name="userF0">전에 재 둔 사용자 음높이 (Hz). 0 이면 userF0Guess 로 시작해서 말하는 동안 잰다</param>
        /// <param name="latencyMs">출력 대기 시간. 블록(40ms) + 계산 시간 + 화면 프레임 간격을 덮어야 한다</param>
        public BeatriceStreamer(string id, byte[] modelBytes, string configJson, int frameSamples = 320,
                                float userF0 = 0f, float userF0Guess = 120f, int latencyMs = 100, float extraSemitones = 0f)
        {
            VoiceId = id;
            _modelBytes = modelBytes;
            _cfg = JsonUtility.FromJson<Config>(configJson);
            if (_cfg == null || _cfg.ir_window == null || _cfg.state_names == null)
                throw new ArgumentException("Beatrice 설정(.json)을 읽을 수 없습니다: " + id);
            _frames = _cfg.block_frames; _inBlock = _cfg.in_block_samples; _outBlock = _cfg.out_block_samples;
            TargetF0 = _cfg.target_f0;
            BlockMs = _frames * 10;
            _elastic = Elastic;
            MaxPendingBlocks = Math.Max(3, (_elastic ? MaxPendingMs : 320) / Math.Max(1, BlockMs));
            _extraSemitones = extraSemitones;

            _dsp = new BeatriceDSP(_cfg.ir_window, seed: 12345);
            _down = new Resampler(24000, 16000, true);
            _block = new float[_inBlock];
            _out24 = new float[_outBlock];
            _out16 = new float[_down.MaxOutput(_outBlock) + 8];

            LatencySamples = Math.Max(_inBlock + frameSamples, 16 * latencyMs);
            TotalLatencySamples = LatencySamples + 16 * Math.Max(0, _cfg.latency_ms - BlockMs);
            _in = new float[_inBlock * (MaxPendingBlocks + 1) + frameSamples * 4];
            _out = new float[LatencySamples + _inBlock * (MaxPendingBlocks + 2) + frameSamples * 4];
            _outCount = LatencySamples;     // 미리 채워 둔 무음 = 고정 지연

            bool known = userF0 >= MinUserF0 && userF0 <= MaxUserF0;
            _userF0 = known ? userF0 : userF0Guess;
            _calibrated = known;
            ApplySemitones();

            _thread = new Thread(Run) { IsBackground = true, Name = "Beatrice " + id, Priority = System.Threading.ThreadPriority.AboveNormal };
            _synthThread = new Thread(RunSynth) { IsBackground = true, Name = "Beatrice synth " + id, Priority = System.Threading.ThreadPriority.AboveNormal };
            _thread.Start();
            _synthThread.Start();
        }

        /// <summary>frame 을 제자리에서 변환된 소리로 바꾼다 (n 샘플, 16kHz). 나오는 소리는 TotalLatencySamples 만큼 늦다</summary>
        public void Process(float[] frame, int n)
        {
            if (!_ready || _failed != null) { Array.Clear(frame, 0, n); return; }   // 모델을 불러오는 동안은 무음 (입력도 쌓지 않는다)
            lock (_gate)
            {
                if (_inCount + n > _in.Length)   // 계산이 한참 밀림 → 오래된 입력 한 블록을 버리고 그만큼 무음으로 갚는다
                {
                    Array.Copy(_in, _inBlock, _in, 0, _inCount - _inBlock);
                    _inCount -= _inBlock;
                    PushOutput(null, _inBlock);
                    _dropped++;
                }
                Array.Copy(frame, 0, _in, _inCount, n);
                _inCount += n;

                // 늘어난 지연 줄이기: 지금 나갈 소리가 쉬는 소리면 늘어난 만큼(최대 한 프레임) 건너뛴다 — 말하는 도중엔 건드리지 않는다
                _keep *= 0.9986f;               // 20ms 마다 → 약 10초에 반
                if (_stretch > (int)_keep)
                {
                    int k = Math.Min(n, _stretch - (int)_keep);
                    if (_outCount >= n + k && Rms(_out, k) < QuietRms)
                    {
                        Array.Copy(_out, k, _out, 0, _outCount - k);
                        _outCount -= k;
                        _stretch -= k;
                    }
                }

                int have = Math.Min(n, _outCount);
                if (have > 0)
                {
                    Array.Copy(_out, 0, frame, 0, have);
                    Array.Copy(_out, have, _out, 0, _outCount - have);
                    _outCount -= have;
                }
                if (have < n)                    // 블록이 제때 안 끝남 → 무음으로 메우고, 늦게 온 소리는 그만큼 늦춰서 이어 내보낸다 (최대 MaxStretchMs, 넘는 만큼만 버림)
                {
                    Array.Clear(frame, have, n - have);
                    _stretch += n - have;
                    int max = _elastic ? 16 * MaxStretchMs : 0;
                    if (_stretch > max) { _debt += _stretch - max; _stretch = max; }
                    if (_elastic) _keep = Math.Max(_keep, Math.Min(_stretch, 16 * KeepMaxMs));
                    _underruns++;
                }
            }
            _wake.Set();
        }

        // ───────────── 작업 스레드 ─────────────

        void Run()
        {
            try
            {
                Open();
                _ready = true;
                while (!_quit)
                {
                    _wake.WaitOne(100);
                    while (!_quit && TakeBlock()) RunBlock();
                }
            }
            catch (Exception ex)
            {
                _failed = ex.GetType().Name + ": " + ex.Message;
            }
            finally
            {
                Close();
            }
        }

        void Open()
        {
            using (var so = new SessionOptions())
            {
                so.IntraOpNumThreads = Math.Max(1, ModelThreads);       // 팀원이 잰 조건 (1스레드 약 16ms). 게임 스레드와 코어를 다투지 않게
                so.InterOpNumThreads = 1;
                so.ExecutionMode = ExecutionMode.ORT_SEQUENTIAL;
                so.GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL;
                _session = new InferenceSession(_modelBytes, so);
            }
            _runOptions = new RunOptions();

            int states = _cfg.state_names.Length;
            _inputNames = new string[2 + states];
            _inputValues = new OrtValue[2 + states];
            _outputNames = new string[OutNames.Length + states];
            _inputNames[0] = "audio"; _inputNames[1] = "pitch_shift";
            _inputValues[0] = OrtValue.CreateTensorValueFromMemory(_block, new long[] { 1, _inBlock });
            _inputValues[1] = OrtValue.CreateTensorValueFromMemory(_shiftArr, ShapeOf("pitch_shift", new long[] { 1 }));
            Array.Copy(OutNames, _outputNames, OutNames.Length);
            int o = 0;
            for (int i = 0; i < states; i++)
            {
                var shape = new long[_cfg.state_ranks[i]];
                for (int j = 0; j < shape.Length; j++) shape[j] = _cfg.state_dims[o++];
                string name = _cfg.state_names[i];
                _inputNames[2 + i] = name;
                float fill = _cfg.state_fill != null && i < _cfg.state_fill.Length ? _cfg.state_fill[i] : 0f;
                _inputValues[2 + i] = Zeros(_session.InputMetadata[name].ElementDataType, shape, fill);
                _outputNames[OutNames.Length + i] = name + "_next";
            }
        }

        long[] ShapeOf(string input, long[] fallback)
        {
            int[] d = _session.InputMetadata[input].Dimensions;
            if (d == null) return fallback;
            var s = new long[d.Length];
            for (int i = 0; i < d.Length; i++) { if (d[i] <= 0) return fallback; s[i] = d[i]; }
            return s;
        }

        static OrtValue Zeros(TensorElementType type, long[] shape, float fill = 0f)
        {
            long n = 1;
            foreach (long d in shape) n *= d;
            switch (type)
            {
                case TensorElementType.Float:
                {
                    var a = new float[n];
                    if (fill != 0f) for (long k = 0; k < n; k++) a[k] = fill;
                    return OrtValue.CreateTensorValueFromMemory(a, shape);
                }
                case TensorElementType.Double: return OrtValue.CreateTensorValueFromMemory(new double[n], shape);
                case TensorElementType.Int64: return OrtValue.CreateTensorValueFromMemory(new long[n], shape);
                case TensorElementType.Int32: return OrtValue.CreateTensorValueFromMemory(new int[n], shape);
                case TensorElementType.Bool: return OrtValue.CreateTensorValueFromMemory(new bool[n], shape);
                default: throw new NotSupportedException("상태 텐서 형식 " + type);
            }
        }

        void Close()
        {
            try
            {
                if (_inputValues != null) foreach (var v in _inputValues) v?.Dispose();
                _runOptions?.Dispose();
                _session?.Dispose();
            }
            catch (Exception) { }
            _inputValues = null; _session = null;
        }

        bool TakeBlock()
        {
            lock (_gate)
            {
                if (_inCount < _inBlock) return false;
                Array.Copy(_in, 0, _block, 0, _inBlock);
                _inCount -= _inBlock;
                Array.Copy(_in, _inBlock, _in, 0, _inCount);
                return true;
            }
        }

        void RunBlock()
        {
            long t0 = Stopwatch.GetTimestamp();
            _shiftArr[0] = _semitones;
            var results = _session.Run(_runOptions, _inputNames, _inputValues, _outputNames);
            float modelMs = (float)((Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency);
            var job = new SynthJob();   // 합성 스레드로 넘길 것 (블록마다 새 배열 — 약 5KB)
            Floats(results[0], ref job.ir); Floats(results[1], ref job.ap); Floats(results[2], ref job.pf); Floats(results[3], ref job.f0);
            Floats(results[4], ref _f0In); Floats(results[5], ref _unv);
            for (int i = 0; i < OutNames.Length; i++) results[i].Dispose();
            for (int i = 2; i < _inputValues.Length; i++)   // 상태: 이번 출력이 다음 입력 (복사 없음)
            {
                _inputValues[i].Dispose();
                _inputValues[i] = results[OutNames.Length + i - 2];
            }

            Calibrate();
            _avgModelMs = _avgModelMs <= 0f ? modelMs : _avgModelMs + (modelMs - _avgModelMs) * 0.05f;

            job.startTicks = t0;
            lock (_synthQueue) _synthQueue.Enqueue(job);
            _synthWake.Set();
        }

        // ───────────── 합성 스레드: 신경망 출력 → 소리 (신경망이 다음 블록을 계산하는 동안 같이 돈다) ─────────────

        sealed class SynthJob { public float[] ir, ap, pf, f0; public long startTicks; }
        readonly Queue<SynthJob> _synthQueue = new Queue<SynthJob>();
        readonly AutoResetEvent _synthWake = new AutoResetEvent(false);

        void RunSynth()
        {
            try
            {
                while (!_quit)
                {
                    _synthWake.WaitOne(100);
                    while (!_quit)
                    {
                        SynthJob job;
                        lock (_synthQueue) { if (_synthQueue.Count == 0) break; job = _synthQueue.Dequeue(); }
                        long t0 = Stopwatch.GetTimestamp();
                        for (int i = 0; i < _frames; i++) _dsp.ProcessFrame(job.ir, job.ap, job.pf, i, _frames, job.f0[i], _out24, i * BeatriceDSP.Hop);
                        int m = _down.Convert(_out24, _outBlock, _out16);
                        lock (_gate) PushOutput(_out16, m);

                        long now = Stopwatch.GetTimestamp();
                        float ms = (float)((now - job.startTicks) * 1000.0 / Stopwatch.Frequency);
                        float synthMs = (float)((now - t0) * 1000.0 / Stopwatch.Frequency);
                        long k = Interlocked.Increment(ref _blocks);
                        _lastBlockMs = ms;
                        _avgBlockMs = k == 1 ? ms : _avgBlockMs + (ms - _avgBlockMs) * 0.05f;
                        _avgSynthMs = k == 1 ? synthMs : _avgSynthMs + (synthMs - _avgSynthMs) * 0.05f;
                    }
                }
            }
            catch (Exception ex)
            {
                _failed = ex.GetType().Name + ": " + ex.Message;
            }
        }

        /// <summary>텐서 → float 배열 (형식이 bool·정수여도 0/1·값으로)</summary>
        static void Floats(OrtValue v, ref float[] buf)
        {
            var info = v.GetTensorTypeAndShape();
            int n = (int)info.ElementCount;
            if (buf == null || buf.Length != n) buf = new float[n];
            switch (info.ElementDataType)
            {
                case TensorElementType.Float: v.GetTensorDataAsSpan<float>().CopyTo(buf); break;
                case TensorElementType.Bool: { var s = v.GetTensorDataAsSpan<bool>(); for (int i = 0; i < n; i++) buf[i] = s[i] ? 1f : 0f; break; }
                case TensorElementType.Int64: { var s = v.GetTensorDataAsSpan<long>(); for (int i = 0; i < n; i++) buf[i] = s[i]; break; }
                case TensorElementType.Double: { var s = v.GetTensorDataAsSpan<double>(); for (int i = 0; i < n; i++) buf[i] = (float)s[i]; break; }
                default: throw new NotSupportedException("출력 텐서 형식 " + info.ElementDataType);
            }
        }

        static float Rms(float[] a, int n)
        {
            double s = 0;
            for (int i = 0; i < n; i++) s += a[i] * a[i];
            return n > 0 ? (float)Math.Sqrt(s / n) : 0f;
        }

        /// <summary>출력 대기열에 붙인다 (src 가 null 이면 무음). 갚을 것이 있으면 앞에서부터 그만큼 버린다. gate 안에서 부른다</summary>
        void PushOutput(float[] src, int m)
        {
            int skip = Math.Min(_debt, m);
            _debt -= skip;
            m -= skip;
            if (_outCount + m > _out.Length) m = _out.Length - _outCount;
            if (m <= 0) return;
            if (src != null) Array.Copy(src, skip, _out, _outCount, m);
            else Array.Clear(_out, _outCount, m);
            _outCount += m;
        }

        /// <summary>사용자 음높이 재기: 모델이 주는 입력 음높이(f0_in) 중 유성음만 모아 가운데 값. 반음 수는 말이 쉬는 블록에서만 바꾼다 (모음 도중에 바뀌면 툭 튄다)</summary>
        void Calibrate()
        {
            if (_f0s.Count >= CalibFullFrames) return;
            bool voiced = false;
            if (_listening)
                for (int i = 0; i < _frames; i++)
                    if (_unv[i] < 0.5f && _f0In[i] >= MinUserF0 && _f0In[i] <= MaxUserF0) { _f0s.Add(_f0In[i]); voiced = true; }
            if (_f0s.Count < CalibFirstFrames) return;
            bool first = !_calibrated, full = _f0s.Count >= CalibFullFrames;
            if (!first && !full && voiced) return;

            var sorted = new List<float>(_f0s);
            sorted.Sort();
            float median = sorted[sorted.Count / 2];
            float want = 12f * Mathf.Log(TargetF0 / median, 2f);
            if (!first && !full && Mathf.Abs(want + _extraSemitones - _semitones) < 0.7f) return;
            _userF0 = median;
            _calibrated = true;
            ApplySemitones();
            if (first || full)
                Debug.Log($"[Beatrice] 사용자 음높이 {median:0}Hz → {VoiceId} 목표 {TargetF0:0}Hz, {_semitones:+0.0;-0.0;0}반음{(full ? " (확정)" : "")}");
        }

        void ApplySemitones()
        {
            _semitones = Mathf.Clamp(12f * Mathf.Log(TargetF0 / Mathf.Max(40f, _userF0), 2f) + _extraSemitones, -24f, 24f);
        }

        public void Dispose()
        {
            _quit = true;
            _wake.Set();
            _synthWake.Set();
            if (_synthThread != null && _synthThread.IsAlive) _synthThread.Join(1000);
            if (_thread != null && _thread.IsAlive) _thread.Join(3000);   // 작업 스레드가 세션을 닫는다
        }
    }
}
