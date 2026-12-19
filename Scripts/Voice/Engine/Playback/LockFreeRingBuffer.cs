using System;
using System.Threading;

namespace CTT.Voice
{
    /// <summary>
    /// 스레드 경계를 넘는 유일한 통로 — 단일 생산자·단일 소비자(SPSC) 무락 프레임 버퍼 (VOI-404).
    /// 생산자: 네트워크 스레드 (수신 패킷을 슬롯에 바로 디코딩)
    /// 소비자: 오디오 스레드 (PlaybackScheduler)
    /// 초기화 때 전량 선할당 → 오디오 스레드에서 메모리 할당·락이 발생하지 않는다 (VOI-405).
    /// </summary>
    public sealed class LockFreeRingBuffer
    {
        readonly float[][] _pcm;
        readonly uint[] _seq;
        readonly byte[] _flags;
        readonly ushort[] _tx;
        readonly long[] _arrival;
        readonly int _mask;
        long _write; // 생산자만 증가
        long _read;  // 소비자만 증가

        public int FrameSamples { get; }
        public int Capacity => _pcm.Length;
        public int Count => (int)(Volatile.Read(ref _write) - Volatile.Read(ref _read));

        public LockFreeRingBuffer(int minCapacityFrames, int frameSamples)
        {
            int cap = 1;
            while (cap < minCapacityFrames) cap <<= 1;
            _mask = cap - 1;
            FrameSamples = frameSamples;
            _pcm = new float[cap][];
            for (int i = 0; i < cap; i++) _pcm[i] = new float[frameSamples];
            _seq = new uint[cap];
            _flags = new byte[cap];
            _tx = new ushort[cap];
            _arrival = new long[cap];
        }

        /// <summary>생산자 전용. 가득 차 있으면 false (오버런).</summary>
        public bool TryWrite(byte[] packet, long arrivalTicks)
        {
            long w = _write;
            if (w - Volatile.Read(ref _read) >= _pcm.Length) return false;
            int i = (int)(w & _mask);
            Pcm16Encoder.Decode(packet, VoicePacket.HeaderSize, _pcm[i], FrameSamples);
            _seq[i] = VoicePacket.Seq(packet);
            _flags[i] = VoicePacket.Flags(packet);
            _tx[i] = VoicePacket.TxCounter(packet);
            _arrival[i] = arrivalTicks;
            Volatile.Write(ref _write, w + 1); // 데이터를 다 쓴 뒤 인덱스 공개
            return true;
        }

        /// <summary>소비자 전용. 비어 있으면 false.</summary>
        public bool TryRead(float[] pcmDst, out uint seq, out byte flags, out ushort tx, out long arrivalTicks)
        {
            long r = _read;
            if (Volatile.Read(ref _write) - r <= 0) { seq = 0; flags = 0; tx = 0; arrivalTicks = 0; return false; }
            int i = (int)(r & _mask);
            Array.Copy(_pcm[i], pcmDst, FrameSamples);
            seq = _seq[i];
            flags = _flags[i];
            tx = _tx[i];
            arrivalTicks = _arrival[i];
            Volatile.Write(ref _read, r + 1);
            return true;
        }
    }

    /// <summary>작은 SPSC 이벤트 큐 (오디오 스레드 → 메인 스레드). 재생 시작 시각 보고용.</summary>
    public sealed class EventRing
    {
        readonly int[] _a;
        readonly uint[] _b;
        readonly long[] _c;
        readonly int _mask;
        long _write, _read;

        public EventRing(int minCapacity)
        {
            int cap = 1;
            while (cap < minCapacity) cap <<= 1;
            _mask = cap - 1;
            _a = new int[cap]; _b = new uint[cap]; _c = new long[cap];
        }

        public bool TryWrite(int a, uint b, long c)
        {
            long w = _write;
            if (w - Volatile.Read(ref _read) >= _a.Length) return false;
            int i = (int)(w & _mask);
            _a[i] = a; _b[i] = b; _c[i] = c;
            Volatile.Write(ref _write, w + 1);
            return true;
        }

        public bool TryRead(out int a, out uint b, out long c)
        {
            long r = _read;
            if (Volatile.Read(ref _write) - r <= 0) { a = 0; b = 0; c = 0; return false; }
            int i = (int)(r & _mask);
            a = _a[i]; b = _b[i]; c = _c[i];
            Volatile.Write(ref _read, r + 1);
            return true;
        }
    }
}
