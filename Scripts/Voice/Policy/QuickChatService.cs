using System;

namespace CatchTheThief.Voice.Policy
{
    public interface IQuickChatService
    {
        /// <summary>프리셋 8종. 인덱스 0부터 12시 방향을 시작으로 시계 방향 (UI-07 휠 배치 순서).</summary>
        string[] Presets { get; }
        /// <summary>VOI-102 퀵챗 전송. 도배 제한(VOI-108)에 걸리면 false와 사유.</summary>
        bool Send(int speaker, int presetId, double now, out string reason);
        /// <summary>수신 (speaker, presetId). 도달 범위(VOI-103) 필터링은 게임 쪽에서 위치를 보고 한다.</summary>
        event Action<int, int> Received;
    }

    /// <summary>프리셋 대사 송수신 (설계 4.4.4 QuickChatService). 음성이 아니므로 지연 없이 즉시 전달된다.</summary>
    public class QuickChatService : IQuickChatService
    {
        static readonly string[] Defaults = { "적 발견", "지원 요청", "이동 중", "엄호 중", "장물 확보", "퇴각", "대기", "확인" };

        readonly IVoiceChannelPolicy policy;

        public event Action<int, int> Received;
        public string[] Presets { get { return Defaults; } }

        public QuickChatService(IVoiceChannelPolicy policy) { this.policy = policy; }

        public bool Send(int speaker, int presetId, double now, out string reason)
        {
            if (presetId < 0 || presetId >= Defaults.Length) { reason = "잘못된 대사"; return false; }
            if (!policy.CanQuickChat(speaker, presetId, now, out reason)) return false;
            policy.OnQuickChat(speaker, presetId, now);
            if (Received != null) Received(speaker, presetId);   // 로컬: 즉시 되돌려 준다. 네트워크 전송은 Facade.VoiceSystem 이 엔진으로 한다
            return true;
        }

        /// <summary>네트워크로 받은 다른 사람의 퀵챗을 게임에 알린다 (Facade.VoiceSystem 이 엔진에서 받아 호출).</summary>
        public void ReceiveRemote(int speaker, int presetId)
        {
            if (presetId < 0 || presetId >= Defaults.Length) return;
            if (Received != null) Received(speaker, presetId);
        }
    }
}
