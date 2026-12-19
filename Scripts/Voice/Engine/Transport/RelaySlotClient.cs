using System;

namespace CTT.Voice
{
    /// <summary>
    /// 슬롯 배정 요청과 유지 (VOI-301, 303, 304).
    /// 배정받을 때까지 0.5초마다 J 재송신, 배정 후 3초마다 K. 릴레이가 재시작돼 R 이 오면 다시 참가한다.
    /// Tick 은 메인 스레드, HandleAux 는 네트워크 스레드.
    /// </summary>
    public sealed class RelaySlotClient
    {
        readonly VoiceUdpClient _udp;
        readonly int _retryMs, _keepMs;
        readonly ushort _tempId;
        readonly byte[] _aux = new byte[VoicePacket.AuxSize];
        volatile int _slot = VoicePacket.SlotUnassigned;
        long _nextJoinMs, _nextKeepMs;

        public byte Slot => (byte)_slot;
        /// <summary>참가할 때 요청할 슬롯 (게임 슬롯과 맞추기 위해). -1 = 릴레이가 정해 주는 대로</summary>
        public volatile int WantedSlot = -1;
        public bool IsAssigned => _slot < VoicePacket.MaxSlots;
        public bool RelayFull => _slot == VoicePacket.SlotFull;

        public RelaySlotClient(VoiceUdpClient udp, int retryMs, int keepAliveMs)
        {
            _udp = udp;
            _retryMs = retryMs;
            _keepMs = keepAliveMs;
            _tempId = (ushort)new Random().Next(1, 65535);
        }

        public void Tick(long nowMs)
        {
            if (!IsAssigned)
            {
                if (nowMs < _nextJoinMs) return;
                byte wanted = (byte)(WantedSlot >= 0 && WantedSlot < VoicePacket.MaxSlots ? WantedSlot + 1 : 0); // 0 = 아무 슬롯
                VoicePacket.WriteAux(_aux, VoicePacket.MagicJoin, (byte)_tempId, (byte)(_tempId >> 8), wanted);
                _udp.Send(_aux, _aux.Length);
                _nextJoinMs = nowMs + _retryMs;
                _nextKeepMs = nowMs + _keepMs;
            }
            else if (nowMs >= _nextKeepMs)
            {
                VoicePacket.WriteAux(_aux, VoicePacket.MagicKeepAlive, Slot, 0, 0);
                _udp.Send(_aux, _aux.Length);
                _nextKeepMs = nowMs + _keepMs;
            }
        }

        /// <summary>네트워크 스레드</summary>
        public void HandleAux(byte[] b)
        {
            if (b[0] == VoicePacket.MagicAssign && (ushort)(b[2] | (b[3] << 8)) == _tempId)
                _slot = b[1];
            else if (b[0] == VoicePacket.MagicRejoin)
                _slot = VoicePacket.SlotUnassigned;
        }

        public void Leave()
        {
            if (IsAssigned)
            {
                VoicePacket.WriteAux(_aux, VoicePacket.MagicLeave, Slot, 0, 0);
                _udp.Send(_aux, _aux.Length);
            }
            _slot = VoicePacket.SlotUnassigned;
        }
    }
}
