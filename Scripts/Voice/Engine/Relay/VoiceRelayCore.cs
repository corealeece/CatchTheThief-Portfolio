using System;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace CTT.Voice.Relay
{
    /// <summary>슬롯(0~4)과 송신 주소의 대응표. 슬롯은 릴레이만 배정한다 (VOI-301).</summary>
    public sealed class SlotTable
    {
        readonly IPEndPoint[] _ep;
        readonly long[] _lastSeen;

        public SlotTable(int capacity) { _ep = new IPEndPoint[capacity]; _lastSeen = new long[capacity]; }

        public int Capacity => _ep.Length;
        public IPEndPoint Get(int slot) => _ep[slot];

        public int Count
        {
            get { int c = 0; foreach (var e in _ep) if (e != null) c++; return c; }
        }

        public int Find(IPEndPoint ep)
        {
            for (int i = 0; i < _ep.Length; i++)
                if (_ep[i] != null && _ep[i].Equals(ep)) return i;
            return -1;
        }

        /// <summary>이미 배정된 주소면 같은 슬롯, 아니면 빈 슬롯. 만원이면 -1.</summary>
        public int Assign(IPEndPoint ep, long nowMs, int wanted = -1)
        {
            int s = Find(ep);
            if (s >= 0) { _lastSeen[s] = nowMs; return s; }
            // 요청한 슬롯(게임 슬롯)이 비어 있으면 그대로 준다 → 릴레이 슬롯 = 게임 슬롯
            if (wanted >= 0 && wanted < _ep.Length && _ep[wanted] == null)
            {
                _ep[wanted] = new IPEndPoint(ep.Address, ep.Port);
                _lastSeen[wanted] = nowMs;
                return wanted;
            }
            for (int i = 0; i < _ep.Length; i++)
            {
                if (_ep[i] != null) continue;
                _ep[i] = new IPEndPoint(ep.Address, ep.Port);
                _lastSeen[i] = nowMs;
                return i;
            }
            return -1;
        }

        public void Touch(int slot, long nowMs) => _lastSeen[slot] = nowMs;
        public void Release(int slot) => _ep[slot] = null;

        /// <summary>timeoutMs 동안 아무 패킷도 없던 슬롯을 회수 (VOI-304: keep-alive 3회 누락)</summary>
        public void Expire(long nowMs, long timeoutMs, Action<int, IPEndPoint> onExpired)
        {
            for (int i = 0; i < _ep.Length; i++)
            {
                if (_ep[i] == null || nowMs - _lastSeen[i] <= timeoutMs) continue;
                var ep = _ep[i];
                _ep[i] = null;
                onExpired?.Invoke(i, ep);
            }
        }
    }

    /// <summary>
    /// 음성 릴레이 (VOI-302, 305, 306, NFR-603). 호스트 PC 에서 게임과 별도로 돈다.
    /// ① 헤더의 슬롯을 믿지 않고 송신 주소로 덮어쓴다 — 타인 사칭 차단
    /// ② 송신자를 제외한 전원에게 fan-out — 역할(경찰/도둑)과 무관한 단일 무전 채널
    /// ③ 포트가 이미 사용 중이면 새로 띄우지 않고 기존 릴레이를 쓴다 — 중복 기동 회피
    /// UnityEngine 비의존: Unity 안(VoiceRelayHost)과 콘솔(Tools/VoiceRelayServer)에서 같은 코드가 돈다.
    /// </summary>
    public sealed class VoiceRelayCore : IDisposable
    {
        public int Port { get; private set; }
        /// <summary>개발용: 송신자 자신에게도 되돌려 보낸다 (1인 테스트·왕복 지연 측정)</summary>
        public bool EchoToSender { get; set; }
        public long ExpireMs { get; set; } = 9000;
        public Action<string> Log = _ => { };

        public bool IsRunning => _running;
        public int ConnectedCount => _slots.Count;
        public long Forwarded => Interlocked.Read(ref _forwarded);
        public long Rejected => Interlocked.Read(ref _rejected);

        readonly SlotTable _slots = new SlotTable(VoicePacket.MaxSlots);
        readonly byte[] _buf = new byte[2048];
        readonly byte[] _aux = new byte[VoicePacket.AuxSize];
        readonly Stopwatch _clock = Stopwatch.StartNew();
        Socket _sock;
        Thread _thread;
        volatile bool _running;
        long _forwarded, _rejected;

        public bool Start(int port, bool echoToSender)
        {
            Port = port;
            EchoToSender = echoToSender;
            var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            try { s.ExclusiveAddressUse = true; } catch { }
            try { s.Bind(new IPEndPoint(IPAddress.Any, port)); }
            catch (SocketException e)
            {
                s.Close();
                Log($"[Relay] 포트 {port} 이미 사용 중({e.SocketErrorCode}) — 실행 중인 릴레이를 그대로 사용합니다 (VOI-306)");
                return false;
            }
            UdpUtil.DisableConnReset(s);
            s.ReceiveTimeout = 500;
            _sock = s;
            _running = true;
            _thread = new Thread(Loop) { IsBackground = true, Name = "VoiceRelay" };
            _thread.Start();
            Log($"[Relay] UDP {port} 에서 시작 (echo={echoToSender})");
            return true;
        }

        void Loop()
        {
            EndPoint from = new IPEndPoint(IPAddress.Any, 0);
            long lastExpire = _clock.ElapsedMilliseconds;
            while (_running)
            {
                int n = 0;
                try { n = _sock.ReceiveFrom(_buf, ref from); }
                catch (SocketException) { n = 0; }
                catch (ObjectDisposedException) { break; }

                long now = _clock.ElapsedMilliseconds;
                if (n > 0) Handle((IPEndPoint)from, n, now);

                if (now - lastExpire >= 1000)
                {
                    lastExpire = now;
                    _slots.Expire(now, ExpireMs, (slot, ep) => Log($"[Relay] 슬롯 {slot} 회수 (keep-alive 끊김: {ep})"));
                }
            }
        }

        void Handle(IPEndPoint ep, int n, long now)
        {
            int slot = _slots.Find(ep);

            if (n == VoicePacket.Size)
            {
                if (slot < 0) { Reply(ep, VoicePacket.MagicRejoin, 0, 0, 0); Interlocked.Increment(ref _rejected); return; }
                _slots.Touch(slot, now);
                _buf[0] = (byte)slot;                       // VOI-302 — 헤더를 믿지 않는다
                FanOut(n, EchoToSender ? -1 : slot);        // VOI-305
                return;
            }
            if (n != VoicePacket.AuxSize) return;

            switch (_buf[0])
            {
                case VoicePacket.MagicJoin:
                {
                    bool isNew = slot < 0;
                    if (isNew) slot = _slots.Assign(ep, now, _buf[3] - 1);   // 4번째 바이트 = 원하는 슬롯 + 1 (0 = 아무 슬롯)
                    Reply(ep, VoicePacket.MagicAssign, slot < 0 ? VoicePacket.SlotFull : (byte)slot, _buf[1], _buf[2]);
                    if (isNew) Log(slot < 0 ? $"[Relay] 만원 — {ep} 거절" : $"[Relay] 슬롯 {slot} 배정 → {ep}");
                    break;
                }
                case VoicePacket.MagicKeepAlive:
                    if (slot < 0) Reply(ep, VoicePacket.MagicRejoin, 0, 0, 0);
                    else _slots.Touch(slot, now);
                    break;
                case VoicePacket.MagicQuickChat:
                    if (slot < 0) { Reply(ep, VoicePacket.MagicRejoin, 0, 0, 0); break; }
                    _slots.Touch(slot, now);
                    _buf[1] = (byte)slot;
                    FanOut(n, EchoToSender ? -1 : slot);
                    break;
                case VoicePacket.MagicLeave:
                    if (slot >= 0) { _slots.Release(slot); Log($"[Relay] 슬롯 {slot} 퇴장"); }
                    break;
            }
        }

        void FanOut(int n, int exclude)
        {
            for (int i = 0; i < _slots.Capacity; i++)
            {
                var ep = _slots.Get(i);
                if (ep == null || i == exclude) continue;
                try { _sock.SendTo(_buf, 0, n, SocketFlags.None, ep); Interlocked.Increment(ref _forwarded); }
                catch (SocketException) { }
            }
        }

        void Reply(IPEndPoint ep, byte magic, byte a, byte c, byte d)
        {
            VoicePacket.WriteAux(_aux, magic, a, c, d);
            try { _sock.SendTo(_aux, 0, _aux.Length, SocketFlags.None, ep); } catch (SocketException) { }
        }

        public void Dispose()
        {
            _running = false;
            try { _sock?.Close(); } catch { }
            _sock = null;
            if (_thread != null && _thread.IsAlive) _thread.Join(700);
            _thread = null;
        }
    }
}
