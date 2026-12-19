namespace CTT.Voice
{
    /// <summary>
    /// 화자(슬롯)별 수신 프레임 적재 (VOI-402). 네트워크 스레드 → 오디오 스레드.
    /// 화자마다 버퍼를 분리해 한 사람의 패킷 폭주가 다른 사람의 재생에 영향을 주지 않게 한다 (NFR-806).
    /// 순서 재정렬과 시간 기준 재생은 오디오 스레드의 PlaybackScheduler 가 seq 로 처리한다.
    /// </summary>
    public sealed class JitterBuffer
    {
        public const int MaxSpeakers = VoicePacket.MaxSlots;
        readonly LockFreeRingBuffer[] _perSpeaker = new LockFreeRingBuffer[MaxSpeakers];
        readonly VoiceMetrics _metrics;

        public JitterBuffer(int frameSamples, VoiceMetrics metrics)
        {
            _metrics = metrics;
            for (int i = 0; i < MaxSpeakers; i++) _perSpeaker[i] = new LockFreeRingBuffer(64, frameSamples);
        }

        /// <summary>네트워크 스레드</summary>
        public void Push(byte[] packet, long arrivalTicks)
        {
            int slot = VoicePacket.Slot(packet);
            if (slot >= MaxSpeakers) return;
            if (_perSpeaker[slot].TryWrite(packet, arrivalTicks)) _metrics.OnPacketReceived();
            else _metrics.OnRingOverrun();
        }

        /// <summary>오디오 스레드가 화자별로 꺼내 간다</summary>
        public LockFreeRingBuffer Speaker(int slot) => _perSpeaker[slot];
    }
}
