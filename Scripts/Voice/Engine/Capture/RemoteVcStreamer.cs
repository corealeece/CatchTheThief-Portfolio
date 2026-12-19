using System;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace CTT.Voice
{
    /// <summary>
    /// Seed-VC 변환 서버(Tools/seed-vc 의 vc_server.py, GPU)와 주고받는 클라이언트.
    /// 20ms 프레임을 seq 번호와 함께 UDP 로 보내고, 서버가 블록 단위로 변환해 같은 seq 로 돌려준 프레임을
    /// "보낸 지 DelayFrames 뒤"에 꺼낸다 → 지연이 항상 일정 (게이트도 그만큼 늦춰 맞춤).
    /// 메인 스레드에서 Process 를 부를 때마다 소켓을 비우므로 스레드 없음.
    /// </summary>
    public sealed class RemoteVcStreamer : IDisposable
    {
        const int Ring = 512;
        readonly Socket _s;
        readonly EndPoint _srv;
        readonly byte[] _tx = new byte[8 + 640], _rx = new byte[2048];
        readonly float[][] _out = new float[Ring][];
        readonly uint[] _tag = new uint[Ring];
        readonly bool[] _has = new bool[Ring];
        readonly int _frame, _extraFrames;
        readonly Stopwatch _clock = Stopwatch.StartNew();
        double _lastRx = -1, _lastHello = -10;

        public bool Ready { get; private set; }
        /// <summary>서버 블록 길이 (프레임)</summary>
        public int BlockFrames { get; private set; }
        /// <summary>서버가 알려준 평균 추론 시간 (ms)</summary>
        public int ServerInferMs { get; private set; }
        /// <summary>보낸 뒤 몇 프레임 지나서 꺼낼지. 처음엔 블록+여유, 실제로 늦게 오면 그만큼 늘어난다 (줄지는 않음 → 지연 일정)</summary>
        public int DelayFrames => Math.Max(_delay, BlockFrames + _extraFrames);
        int _delay;
        readonly int[] _lagWin = new int[250]; int _lagN, _lagI; double _lastAdjust;
        uint _lastSent;
        /// <summary>최근 도착한 프레임이 보낸 뒤 몇 프레임 만에 왔나</summary>
        public int LastLagFrames { get; private set; }
        public int LatencySamples => DelayFrames * _frame;
        public long Missing { get; private set; }
        /// <summary>고른 목소리 번호 (0 = 여자, 1 = 남자). 1초마다 서버에 다시 알려줘서 서버를 껐다 켜도 맞춰짐</summary>
        public int Voice { get => _voice; set { if (_voice != value) { _voice = value; SendVoice(); } } }
        int _voice;
        /// <summary>서버가 지금 쓰고 있는 목소리 번호 (-1 = 모름)</summary>
        public int ServerVoice { get; private set; } = -1;
        void SendVoice() { try { _s.SendTo(new[] { (byte)'V', (byte)'C', (byte)'V', (byte)'O', (byte)_voice }, _srv); } catch (SocketException) { } }
        /// <summary>지금 쉬는 중인가 (VoiceSystem 이 매 프레임 알려줌). 쉬는 게 DelayFrames 이상 이어졌을 때만 기다리는 시간을 줄인다</summary>
        public bool Quiet { get; set; }
        int _quietRun;
        readonly float[] _last;
        bool _lastMissed = true;
        public long Received { get; private set; }
        /// <summary>준비됐고 최근 2초 안에 변환 결과가 왔다 (보내기 시작한 직후는 봐줌)</summary>
        public bool Alive => Ready && _clock.Elapsed.TotalSeconds - _lastRx < 5;
        double _readyAt;

        public RemoteVcStreamer(int port, int frameSamples = 320, int extraFrames = 10)
        {
            _frame = frameSamples;
            _extraFrames = extraFrames;
            _s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { Blocking = false };
            _s.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            _srv = new IPEndPoint(IPAddress.Loopback, port);
            for (int i = 0; i < Ring; i++) _out[i] = new float[frameSamples];
            _last = new float[frameSamples];
            _tx[0] = (byte)'V'; _tx[1] = (byte)'C'; _tx[2] = (byte)'I'; _tx[3] = (byte)'N';
        }

        /// <summary>0.5초마다 연결 확인 패킷</summary>
        public void Hello()
        {
            double t = _clock.Elapsed.TotalSeconds;
            if (t - _lastHello < 1.0) return;
            _lastHello = t;
            try { _s.SendTo(new[] { (byte)'V', (byte)'C', (byte)'H', (byte)'I' }, _srv); } catch (SocketException) { }
            SendVoice();
        }

        public void Poll()
        {
            try
            {
                while (_s.Available > 0)
                {
                    EndPoint from = new IPEndPoint(IPAddress.Any, 0);
                    int n = _s.ReceiveFrom(_rx, ref from);
                    if (n < 4 || _rx[0] != 'V' || _rx[1] != 'C') continue;
                    if (_rx[2] == 'O' && _rx[3] == 'K' && n >= 12)
                    {
                        if (!Ready) _readyAt = _clock.Elapsed.TotalSeconds;
                        BlockFrames = BitConverter.ToInt32(_rx, 4);
                        ServerInferMs = BitConverter.ToInt32(_rx, 8);
                        if (n >= 16) ServerVoice = BitConverter.ToInt32(_rx, 12);
                        Ready = true;
                        _lastRx = _clock.Elapsed.TotalSeconds; // 서버가 살아 있음 (LLVC 로 넘어갔다가 다시 돌아올 수 있게)
                    }
                    else if (_rx[2] == 'O' && _rx[3] == 'T' && n >= 8 + _frame * 2)
                    {
                        uint seq = BitConverter.ToUInt32(_rx, 4);
                        int k = (int)(seq % Ring);
                        var dst = _out[k];
                        for (int i = 0; i < _frame; i++) dst[i] = BitConverter.ToInt16(_rx, 8 + i * 2) / 32768f;
                        _tag[k] = seq; _has[k] = true;
                        int lag = (int)(_lastSent - seq);
                        if (lag >= 0 && lag < 200 && _clock.Elapsed.TotalSeconds - _readyAt > 3) // 시작 3초(워밍업)는 무시
                        {
                            LastLagFrames = lag;
                            _lagWin[_lagI] = lag; _lagI = (_lagI + 1) % _lagWin.Length; if (_lagN < _lagWin.Length) _lagN++;
                            AdjustDelay(lag);
                        }
                        _lastRx = _clock.Elapsed.TotalSeconds;
                        Received++;
                    }
                }
            }
            catch (SocketException) { } // 서버가 꺼져 있으면 ConnectionReset 이 올 수 있음
        }

        /// <summary>최근 약 5초 동안 가장 늦게 온 프레임 + 3 으로 기다리는 시간을 맞춘다. 늘릴 땐 바로, 줄일 땐 2초에 한 번만</summary>
        void AdjustDelay(int lag)
        {
            double now = _clock.Elapsed.TotalSeconds;
            if (lag + 2 > DelayFrames) { _delay = Math.Min(lag + 3, 75); _lastAdjust = now; return; }
            if (now - _lastAdjust < 2 || _lagN < 100) return;
            if (_quietRun < DelayFrames + 5) return;   // 말하는 중(또는 변환된 말이 아직 나오는 중)엔 줄이지 않음 → 끊김/튐 방지
            int mx = 0; for (int i = 0; i < _lagN; i++) if (_lagWin[i] > mx) mx = _lagWin[i];
            int target = mx + 3;
            if (target < DelayFrames - 2) { _delay = target; _lastAdjust = now; }
        }

        /// <summary>frame(16kHz, n=320)을 보내고, DelayFrames 전에 보낸 프레임의 변환 결과로 제자리 교체 (없으면 무음)</summary>
        public void Process(float[] frame, int n, uint seq)
        {
            _tx[4] = (byte)seq; _tx[5] = (byte)(seq >> 8); _tx[6] = (byte)(seq >> 16); _tx[7] = (byte)(seq >> 24);
            for (int i = 0; i < n; i++)
            {
                int v = (int)Math.Round(Math.Max(-1f, Math.Min(1f, frame[i])) * 32767f);
                _tx[8 + i * 2] = (byte)v; _tx[9 + i * 2] = (byte)(v >> 8);
            }
            try { _s.SendTo(_tx, 8 + n * 2, SocketFlags.None, _srv); } catch (SocketException) { }
            _lastSent = seq;
            _quietRun = Quiet ? _quietRun + 1 : 0;
            Hello();   // 1초마다 살아 있는지 확인
            Poll();

            uint want = seq - (uint)DelayFrames;
            int k = (int)(want % Ring);
            if (_has[k] && _tag[k] == want)
            {
                Array.Copy(_out[k], frame, n);
                _has[k] = false;
                if (_lastMissed)   // 빠졌다가 다시 올 때 '딱' 소리 안 나게 5ms 동안 서서히 키움
                {
                    int r = Math.Min(n, 80);
                    for (int i = 0; i < r; i++) frame[i] *= i / (float)r;
                }
                _lastMissed = false;
            }
            else
            {
                // 못 받은 프레임: 무음으로 뚝 끊지 않고, 직전 프레임을 거꾸로 이어 붙이며 20ms 동안 줄여서 부드럽게 비움
                if (!_lastMissed)
                    for (int i = 0; i < n; i++) frame[i] = _last[n - 1 - i] * (1f - i / (float)n);
                else
                    Array.Clear(frame, 0, n);
                _lastMissed = true;
                if (_lastRx >= 0) Missing++;
            }
            Array.Copy(frame, _last, n);
        }

        public void Reset()
        {
            Array.Clear(_has, 0, Ring);
            try { _s.SendTo(new[] { (byte)'V', (byte)'C', (byte)'R', (byte)'S' }, _srv); } catch (SocketException) { }
        }

        public void Dispose() { try { _s.Close(); } catch { } }
    }
}
