using System;
using System.Globalization;
using System.IO;
using System.Threading;
using UnityEngine;

namespace CTT.Voice
{
    /// <summary>
    /// 계측값 수집 (VOI-504, NFR-801~804). 카운터는 Interlocked 로만 갱신하므로 어느 스레드에서 불러도 된다.
    /// 1초마다 메인 스레드에서 스냅샷을 만들고, 켜져 있으면 Logs/voice_metrics_*.csv 에 한 줄씩 쓴다 (설계 2.7).
    /// 인수 기준: 초당 프레임 50±0.1 / 오버런 0 / 유실률 1% 미만 / 언더런 100ms 미만.
    /// </summary>
    public sealed class VoiceMetrics : IDisposable
    {
        long _framesCaptured, _captureOverrun, _lostCaptureFrames, _sent, _recv, _lost, _reordered, _late,
             _ringOverrun, _underrunSamples, _micRestarts, _catchUps, _catchUpMs;

        public void OnFrameCaptured() => Interlocked.Increment(ref _framesCaptured);
        public void AddCaptureOverrun(int lostFrames) { Interlocked.Increment(ref _captureOverrun); Interlocked.Add(ref _lostCaptureFrames, lostFrames); }
        public void OnSent() => Interlocked.Increment(ref _sent);
        public void OnPacketReceived() => Interlocked.Increment(ref _recv);
        public void AddLost(int n) => Interlocked.Add(ref _lost, n);
        public void AddReordered() => Interlocked.Increment(ref _reordered);
        public void AddLate() => Interlocked.Increment(ref _late);
        public void OnRingOverrun() => Interlocked.Increment(ref _ringOverrun);
        public void AddUnderrunSamples(int n) => Interlocked.Add(ref _underrunSamples, n);
        public void OnMicRestart() => Interlocked.Increment(ref _micRestarts);
        /// <summary>11/27: 늦게 온 패킷을 버리지 않고 재생을 그만큼 늦춰 이어 붙였다 (ms)</summary>
        public void AddCatchUp(int ms) { Interlocked.Increment(ref _catchUps); Interlocked.Add(ref _catchUpMs, ms); }

        public struct Snapshot
        {
            public float framesPerSec;
            public long captureOverrun, lostCaptureFrames, sent, received, lostPackets, reordered, late, ringOverrun, micRestarts, catchUps, catchUpMs;
            public float underrunMs;      // 직전 1초 구간
            public float underrunMsTotal;
            public float lossRate;        // 누적 유실률
            public int bufferMs;
            public float rms;
        }

        public Snapshot Last { get; private set; }

        readonly int _outRate;
        long _prevFrames, _prevUnderrun;
        double _prevTime = -1;
        StreamWriter _csv;

        public VoiceMetrics(int outputRate) { _outRate = Math.Max(1, outputRate); }

        public static string LogDir => Path.GetFullPath(Path.Combine(Application.dataPath, "..", "Logs"));

        /// <summary>메인 스레드, 1초 주기</summary>
        public void Tick(double now, int slot, float rms, int bufferMs, bool writeCsv)
        {
            long f = Interlocked.Read(ref _framesCaptured);
            long u = Interlocked.Read(ref _underrunSamples);
            double dt = _prevTime < 0 ? 1 : Math.Max(0.001, now - _prevTime);
            long recv = Interlocked.Read(ref _recv), lost = Interlocked.Read(ref _lost);

            var s = new Snapshot
            {
                framesPerSec = (float)((f - _prevFrames) / dt),
                captureOverrun = Interlocked.Read(ref _captureOverrun),
                lostCaptureFrames = Interlocked.Read(ref _lostCaptureFrames),
                sent = Interlocked.Read(ref _sent),
                received = recv,
                lostPackets = lost,
                reordered = Interlocked.Read(ref _reordered),
                late = Interlocked.Read(ref _late),
                ringOverrun = Interlocked.Read(ref _ringOverrun),
                micRestarts = Interlocked.Read(ref _micRestarts),
                catchUps = Interlocked.Read(ref _catchUps),
                catchUpMs = Interlocked.Read(ref _catchUpMs),
                underrunMs = (float)((u - _prevUnderrun) * 1000.0 / _outRate / dt),
                underrunMsTotal = (float)(u * 1000.0 / _outRate),
                lossRate = recv + lost > 0 ? (float)lost / (recv + lost) : 0f,
                bufferMs = bufferMs,
                rms = rms,
            };
            Last = s;
            _prevFrames = f;
            _prevUnderrun = u;
            _prevTime = now;

            if (!writeCsv) return;
            try
            {
                if (_csv == null)
                {
                    Directory.CreateDirectory(LogDir);
                    string path = Path.Combine(LogDir, $"voice_metrics_{DateTime.Now:yyyyMMdd_HHmm}.csv");
                    _csv = new StreamWriter(path, false) { AutoFlush = true };
                    _csv.WriteLine("timestampMs,slot,framesPerSec,overrun,lostFrames,bufferMs,underrunMs,lostPackets,reorderedPackets,rms");
                }
                var ci = CultureInfo.InvariantCulture;
                _csv.WriteLine(string.Join(",",
                    ((long)(now * 1000)).ToString(ci), slot.ToString(ci), s.framesPerSec.ToString("0.00", ci),
                    s.captureOverrun.ToString(ci), s.lostCaptureFrames.ToString(ci), s.bufferMs.ToString(ci),
                    s.underrunMs.ToString("0.0", ci), s.lostPackets.ToString(ci), s.reordered.ToString(ci), s.rms.ToString("0.0000", ci)));
            }
            catch (Exception e) { Debug.LogWarning("[Voice] metrics csv 실패: " + e.Message); }
        }

        public void Dispose() { _csv?.Dispose(); _csv = null; }
    }

    /// <summary>latency_roundtrip_*.csv — 실측 왕복 지연이 설정값 ±100ms 인지 검증 (NFR-804)</summary>
    public sealed class LatencyLog : IDisposable
    {
        StreamWriter _csv;

        public void Write(double sendMs, double playMs, int configuredMs, int slot, bool isBot)
        {
            try
            {
                if (_csv == null)
                {
                    Directory.CreateDirectory(VoiceMetrics.LogDir);
                    string path = Path.Combine(VoiceMetrics.LogDir, $"latency_roundtrip_{DateTime.Now:yyyyMMdd}.csv");
                    bool exists = File.Exists(path);
                    _csv = new StreamWriter(path, true) { AutoFlush = true };
                    if (!exists) _csv.WriteLine("sendTickMs,playTickMs,measuredDelayMs,configuredDelayMs,speakerSlot,isBot");
                }
                var ci = CultureInfo.InvariantCulture;
                _csv.WriteLine($"{sendMs.ToString("0.0", ci)},{playMs.ToString("0.0", ci)},{(playMs - sendMs).ToString("0.0", ci)},{configuredMs},{slot},{(isBot ? 1 : 0)}");
            }
            catch (Exception e) { Debug.LogWarning("[Voice] latency csv 실패: " + e.Message); }
        }

        public void Dispose() { _csv?.Dispose(); _csv = null; }
    }
}
