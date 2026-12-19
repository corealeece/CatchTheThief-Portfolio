namespace CTT.Voice
{
    /// <summary>
    /// 설계명세서 2.5.2 음성 패킷 — 648 byte 고정 (MTU 1,500 내, VOI-207).
    /// UnityEngine 을 참조하지 않는다: 별도 콘솔 릴레이 서버(Tools/VoiceRelayServer)와 소스를 공유한다.
    ///
    ///  0  1B slot      릴레이가 송신 주소로 덮어쓴다 (VOI-302)
    ///  1  1B flags     bit0 발화 시작 · bit1 발화 종료 · bit2 봇 주입(개발 계측 전용) · bit3 가까이(대면) 말 — 없으면 무전
    ///  2  2B reserved  → 송신 패킷 카운터(uint16)로 사용. 유실/순서 뒤바뀜 계측용 (NFR-801~803)
    ///  4  4B seq       전송 횟수가 아니라 마이크 프레임 카운터 (VOI-208)
    ///  8 640B pcm      모노 16bit PCM, 16kHz, 320 샘플 = 20ms
    ///
    /// 보조 패킷 4 byte: J(참가 요청) · A(슬롯 배정) · K(유지) · Q(퀵챗) · L(퇴장) · R(재참가 요청)
    /// </summary>
    public static class VoicePacket
    {
        public const int Size = 648;
        public const int HeaderSize = 8;
        public const int PcmBytes = 640;
        public const int FrameSamples = 320;
        public const int AuxSize = 4;
        public const int MaxSlots = 5;

        public const byte SlotUnassigned = 0xFF;
        public const byte SlotFull = 0xFE;

        public const byte FlagStart = 1 << 0;
        public const byte FlagEnd = 1 << 1;
        public const byte FlagBotDev = 1 << 2;
        /// <summary>대면(근거리) 음성 — 받는 쪽이 거리·방향으로 크기를 정하고 무전 효과 없이 재생 (11/14). 없으면 무전</summary>
        public const byte FlagProximity = 1 << 3;

        public const byte MagicJoin = (byte)'J';
        public const byte MagicAssign = (byte)'A';
        public const byte MagicKeepAlive = (byte)'K';
        public const byte MagicQuickChat = (byte)'Q';
        public const byte MagicLeave = (byte)'L';
        public const byte MagicRejoin = (byte)'R';

        public static void WriteHeader(byte[] b, byte slot, byte flags, ushort txCounter, uint seq)
        {
            b[0] = slot;
            b[1] = flags;
            b[2] = (byte)txCounter;
            b[3] = (byte)(txCounter >> 8);
            b[4] = (byte)seq;
            b[5] = (byte)(seq >> 8);
            b[6] = (byte)(seq >> 16);
            b[7] = (byte)(seq >> 24);
        }

        public static byte Slot(byte[] b) => b[0];
        public static byte Flags(byte[] b) => b[1];
        public static ushort TxCounter(byte[] b) => (ushort)(b[2] | (b[3] << 8));
        public static uint Seq(byte[] b) => (uint)(b[4] | (b[5] << 8) | (b[6] << 16) | (b[7] << 24));

        public static void WriteAux(byte[] b, byte magic, byte a, byte c, byte d)
        {
            b[0] = magic; b[1] = a; b[2] = c; b[3] = d;
        }
    }
}
