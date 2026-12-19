using System.Net.Sockets;

namespace CTT.Voice
{
    /// <summary>UnityEngine 비의존 — 콘솔 릴레이와 공유.</summary>
    public static class UdpUtil
    {
        /// <summary>
        /// Windows 에서는 상대 포트가 닫혀 ICMP Port Unreachable 이 오면 다음 Receive 가
        /// ConnectionReset 예외를 던진다. 한 클라이언트가 나가면 릴레이 전체 수신이 흔들리므로 끈다.
        /// </summary>
        public static void DisableConnReset(Socket s)
        {
            try
            {
                const int SIO_UDP_CONNRESET = -1744830452; // 0x9800000C
                s.IOControl((IOControlCode)SIO_UDP_CONNRESET, new byte[] { 0, 0, 0, 0 }, null);
            }
            catch { /* Windows 외 플랫폼 */ }
        }
    }
}
