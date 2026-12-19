using System;
using UnityEngine;

namespace CTT.Voice
{
    /// <summary>20ms 프레임(16kHz, 320 샘플) 하나가 준비될 때마다 호출. 배열은 재사용되므로 보관하지 말 것.</summary>
    public delegate void VoiceFrameSink(float[] frame, uint frameCounter);

    /// <summary>무전에 올릴 프레임의 공급원. 사람은 마이크, 봇은 RadioInjector — 이후 경로는 동일.</summary>
    public interface IVoiceFrameSource
    {
        void Pump(VoiceFrameSink sink);
    }

    /// <summary>
    /// 마이크 장치 조회·선택, 실제 경과 시간 기준 20ms 프레임 추출, 중단 감시 (VOI-201~204, VOI-501~503).
    /// 메인 스레드 전용 (Unity Microphone API).
    /// 마이크는 송신 여부와 무관하게 계속 돌린다 → V 키를 눌렀을 때 장치 기동 지연이 없고,
    /// frameCounter 가 실제 시간과 함께 증가하므로 seq 로 침묵 길이를 복원할 수 있다 (VOI-208).
    /// </summary>
    public sealed class MicCaptureService : IVoiceFrameSource
    {
        const int LoopSec = 3; // 루프 버퍼 길이. 메인 스레드가 이만큼 멈추면 유실(오버런)

        readonly VoiceConfig _cfg;
        readonly VoiceMetrics _metrics;

        public string Device { get; private set; }       // null = 기본 장치
        public int DeviceRate { get; private set; }
        public bool IsCapturing { get; private set; }
        public float Level { get; private set; }
        /// <summary>마이크 크기 (설정 화면, 11/25). 1 = 그대로, 2 = 두 배. 보이스 체인저·말소리 감지 앞에서 곱한다</summary>
        public float Gain = 1f;
        public uint FrameCounter => _counter;
        public string LastEvent { get; private set; } = "";

        AudioClip _clip;
        int _readPos, _chunk;
        float[] _chunkBuf = new float[480];
        float[] _rsOut = new float[480];
        readonly float[] _frame;
        int _fill;
        uint _counter;
        Resampler _rs;
        /// <summary>디버그: 리샘플 전 마이크 원본(장치 샘플레이트) 블록을 그대로 받아 본다 (src, n)</summary>
        public Action<float[], int> RawTap;
        double _lastPumpTime, _lastProgressTime;
        int _lastWatchPos = -1;

        public MicCaptureService(VoiceConfig cfg, VoiceMetrics metrics)
        {
            _cfg = cfg;
            _metrics = metrics;
            _frame = new float[cfg.FrameSamples];
        }

        public static string[] ListDevices() => Microphone.devices;

        public bool Select(string device)
        {
            Stop();
            Device = string.IsNullOrEmpty(device) ? null : device;
            return Start();
        }

        public bool Start()
        {
            var devs = Microphone.devices;
            if (devs.Length == 0) { LastEvent = "마이크 장치 없음"; IsCapturing = false; return false; }
            if (Device != null && Array.IndexOf(devs, Device) < 0)
            {
                LastEvent = $"'{Device}' 장치 없음 → 기본 장치 사용";
                Device = null;
            }

            Microphone.GetDeviceCaps(Device, out int minF, out int maxF);
            int rate = 48000;
            if (minF != 0 || maxF != 0) rate = Mathf.Clamp(rate, minF, maxF);

            _clip = Microphone.Start(Device, true, LoopSec, rate);
            if (_clip == null) { LastEvent = "마이크 시작 실패"; IsCapturing = false; return false; }

            DeviceRate = _clip.frequency;
            if (_rs == null || _rs.HighQuality != _cfg.hqResample) _rs = new Resampler(DeviceRate, _cfg.sampleRate, _cfg.hqResample);
            else if (_rs.SourceRate != DeviceRate) _rs.Rebuild(DeviceRate, _cfg.sampleRate); // VOI-503

            _chunk = Math.Max(1, DeviceRate / 100); // 10ms 단위로 읽는다 (GetData 가 배열 길이만큼 읽으므로 고정 크기)
            if (_chunkBuf.Length != _chunk) _chunkBuf = new float[_chunk];
            if (_rsOut.Length < _rs.MaxOutput(_chunk)) _rsOut = new float[_rs.MaxOutput(_chunk)];

            _readPos = Microphone.GetPosition(Device);
            _fill = 0;
            _lastPumpTime = _lastProgressTime = Time.realtimeSinceStartupAsDouble;
            _lastWatchPos = -1;
            IsCapturing = true;
            Debug.Log($"[Voice] 마이크 '{Device ?? devs[0]}' {DeviceRate}Hz → {_cfg.sampleRate}Hz, {_cfg.frameMs}ms = {_cfg.FrameSamples} 샘플");
            return true;
        }

        public void Stop()
        {
            if (IsCapturing) Microphone.End(Device);
            IsCapturing = false;
            _clip = null;
        }

        /// <summary>새로 쌓인 마이크 샘플을 읽어 20ms 프레임 단위로 sink 에 넘긴다 (매 Update).</summary>
        public void Pump(VoiceFrameSink sink)
        {
            if (!IsCapturing || _clip == null) return;
            int pos = Microphone.GetPosition(Device);
            if (pos < 0) return;

            double now = Time.realtimeSinceStartupAsDouble;
            double gap = now - _lastPumpTime;
            _lastPumpTime = now;
            if (gap > LoopSec - 0.25) // 루프 버퍼를 한 바퀴 넘게 못 읽음 → 유실
                _metrics.AddCaptureOverrun((int)(gap * 1000 / _cfg.frameMs));

            int len = _clip.samples;
            int avail = pos - _readPos;
            if (avail < 0) avail += len;

            while (avail >= _chunk)
            {
                _clip.GetData(_chunkBuf, _readPos); // 루프 클립 끝을 넘으면 Unity 가 앞으로 감아서 읽는다
                _readPos = (_readPos + _chunk) % len;
                avail -= _chunk;

                RawTap?.Invoke(_chunkBuf, _chunk); // (Convert 가 예전 방식에선 제자리 수정하므로 먼저)
                int m = _rs.Convert(_chunkBuf, _chunk, _rsOut);
                for (int i = 0; i < m; i++)
                {
                    _frame[_fill++] = Gain == 1f ? _rsOut[i] : Mathf.Clamp(_rsOut[i] * Gain, -1f, 1f);
                    if (_fill < _frame.Length) continue;
                    _fill = 0;
                    _counter++;
                    Level = Pcm16Encoder.Rms(_frame, _frame.Length);
                    _metrics.OnFrameCaptured();
                    sink?.Invoke(_frame, _counter);
                }
            }
        }

        /// <summary>0.5초 주기. 장치 소실·캡처 정지를 감지해 복구한다 (VOI-501~503).</summary>
        public void WatchdogTick()
        {
            double now = Time.realtimeSinceStartupAsDouble;
            var devs = Microphone.devices;

            if (Device != null && Array.IndexOf(devs, Device) < 0)
            {
                LastEvent = $"'{Device}' 장치 소실 → 기본 장치로 전환";
                Debug.LogWarning("[Voice] " + LastEvent);
                _metrics.OnMicRestart();
                Stop(); Device = null; Start();
                return;
            }
            if (!IsCapturing)
            {
                if (devs.Length > 0) { LastEvent = "마이크 재연결"; _metrics.OnMicRestart(); Start(); }
                return;
            }

            int pos = Microphone.GetPosition(Device);
            if (pos != _lastWatchPos) { _lastWatchPos = pos; _lastProgressTime = now; return; }
            if (now - _lastProgressTime > 1.0 || !Microphone.IsRecording(Device))
            {
                LastEvent = "캡처 정지 감지 → 재시작";
                Debug.LogWarning("[Voice] " + LastEvent);
                _metrics.OnMicRestart();
                Stop(); Start();
            }
        }
    }
}
