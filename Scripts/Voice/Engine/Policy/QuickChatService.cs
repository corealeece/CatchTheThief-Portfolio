using System;
using System.Collections.Concurrent;

namespace CTT.Voice
{
    /// <summary>
    /// 퀵챗 프리셋 8종 송수신 (VOI-102, 103). 음성이 아니므로 지연 없이 즉시 전달한다.
    /// 판단이 늦은 봇이 먼저 퀵챗으로 짧게 응답하는 완충 수단이기도 하다 (BOT-211) — 사람도 똑같이 쓸 수 있다.
    /// </summary>
    public sealed class QuickChatService
    {
        public string[] Presets { get; }

        /// <summary>(보낸 슬롯, 프리셋 번호, 내가 보낸 것인지) — 메인 스레드에서 호출</summary>
        public event Action<int, int, bool> OnReceive;

        readonly VoiceChannelPolicy _policy;
        readonly Action<byte> _send;
        readonly ConcurrentQueue<int> _inbox = new ConcurrentQueue<int>();

        public QuickChatService(string[] presets, VoiceChannelPolicy policy, Action<byte> send)
        {
            Presets = presets;
            _policy = policy;
            _send = send;
        }

        public string Text(int id) => id >= 0 && id < Presets.Length ? Presets[id] : $"#{id}";

        public bool Send(int id, int speaker, int mySlot, double now, out float remainSec)
        {
            remainSec = 0;
            if (id < 0 || id >= Presets.Length) return false;
            if (!_policy.CanQuickChat(speaker, now, out remainSec)) return false;
            _policy.OnQuickChat(speaker, now);
            _send((byte)id);
            OnReceive?.Invoke(mySlot, id, true);
            return true;
        }

        /// <summary>네트워크 스레드</summary>
        public void EnqueueFromNetwork(int slot, int id) => _inbox.Enqueue((slot << 8) | (id & 0xFF));

        /// <summary>메인 스레드 (VoiceSystem.Update)</summary>
        public void Dispatch()
        {
            while (_inbox.TryDequeue(out int v)) OnReceive?.Invoke(v >> 8, v & 0xFF, false);
        }
    }
}
