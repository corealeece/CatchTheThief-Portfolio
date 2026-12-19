using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace CTT.Voice
{
    /// <summary>
    /// 음성 패킷 송수신 (VOI-207). Send 는 메인 스레드, ReceiveLoop 는 전용 네트워크 스레드.
    /// 게임 트래픽(Steam Relay)과 경로를 분리해 게임 혼잡이 음성 지연으로 번지지 않게 한다.
    /// </summary>
    public sealed class VoiceUdpClient : IDisposable
    {
        Socket _sock;
        IPEndPoint _relay;
        Thread _rx;
        volatile bool _running;

        /// <summary>네트워크 스레드에서 호출 — 648 byte 음성 패킷</summary>
        public Action<byte[], int> OnVoice;
        /// <summary>네트워크 스레드에서 호출 — 4 byte 보조 패킷</summary>
        public Action<byte[]> OnAux;

        public long SendErrors;
        public IPEndPoint Relay => _relay;

        public void Start(string host, int port)
        {
            if (!IPAddress.TryParse(host, out var ip))
                ip = Array.Find(Dns.GetHostAddresses(host), a => a.AddressFamily == AddressFamily.InterNetwork);
            _relay = new IPEndPoint(ip, port);

            _sock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            _sock.Bind(new IPEndPoint(IPAddress.Any, 0));
            UdpUtil.DisableConnReset(_sock);
            _sock.ReceiveTimeout = 500;

            _running = true;
            _rx = new Thread(ReceiveLoop) { IsBackground = true, Name = "VoiceUdpRx" };
            _rx.Start();
        }

        Action<byte[], int> _tunnel;

        /// <summary>UDP 소켓 대신 게임 연결(Steam 릴레이 등)로 보낸다 — 참가자 PC. 받은 것은 Inject 로 넣어 준다</summary>
        public void StartTunnel(Action<byte[], int> send) { _tunnel = send; }

        /// <summary>터널로 받은 패킷 한 개 (메인 스레드)</summary>
        public void Inject(byte[] buf, int n)
        {
            if (n == VoicePacket.Size) OnVoice?.Invoke(buf, n);
            else if (n == VoicePacket.AuxSize) OnAux?.Invoke(buf);
        }

        public void Send(byte[] buf, int len)
        {
            if (_tunnel != null) { _tunnel(buf, len); return; }
            var s = _sock;
            if (s == null) return;
            try { s.SendTo(buf, 0, len, SocketFlags.None, _relay); }
            catch (SocketException) { Interlocked.Increment(ref SendErrors); }
            catch (ObjectDisposedException) { }
        }

        void ReceiveLoop()
        {
            var buf = new byte[2048];
            EndPoint from = new IPEndPoint(IPAddress.Any, 0);
            while (_running)
            {
                int n;
                try { n = _sock.ReceiveFrom(buf, ref from); }
                catch (SocketException) { continue; }          // 타임아웃 등 — _running 재확인
                catch (ObjectDisposedException) { break; }
                if (!_relay.Equals(from)) continue;           // 릴레이 외 발신자는 무시

                if (n == VoicePacket.Size) OnVoice?.Invoke(buf, n);
                else if (n == VoicePacket.AuxSize) OnAux?.Invoke(buf);
            }
        }

        public void Dispose()
        {
            _running = false;
            try { _sock?.Close(); } catch { }
            _sock = null;
            if (_rx != null && _rx.IsAlive) _rx.Join(700);
            _rx = null;
        }
    }
}
