using System.Collections.Generic;

namespace CatchTheThief.Voice.Policy
{
    public interface IVoiceChannelPolicy
    {
        /// <summary>VOI-106 쿨다운 중이거나 이미 송신 중이면 false와 사유를 돌려준다.</summary>
        bool CanTransmit(int speaker, double now, out string reason);
        void OnTransmitBegin(int speaker, double now);
        /// <summary>VOI-106 송신 종료 시점부터 쿨다운 시작 (V를 뗀 경우와 1회 제한으로 자동 종료한 경우 모두).</summary>
        void OnTransmitEnd(int speaker, double now);
        /// <summary>VOI-107 1회 송신 제한에 도달했는가.</summary>
        bool ShouldAutoEnd(int speaker, double now);
        /// <summary>VOI-108 퀵챗 도배 제한 (최소 간격, 동일 대사 연속 횟수). 무전 쿨다운과는 무관하다.</summary>
        bool CanQuickChat(int speaker, int presetId, double now, out string reason);
        void OnQuickChat(int speaker, int presetId, double now);

        bool IsTransmitting(int speaker);
        float TransmitRemaining(int speaker, double now);
        float CooldownRemaining(int speaker, double now);
    }

    /// <summary>
    /// 무전 채널 정책 (설계 4.4.4 VoiceChannelPolicy). 쿨다운 15초, 1회 송신 8초, 퀵챗 최소 간격 0.5초를 한 객체가 관리하며,
    /// 사람과 봇이 같은 객체를 통과한다 — 봇 전용 규칙이 없으므로 규칙 차이가 판별 단서가 되지 않는다 (VOI-106~108, BOT-217).
    /// </summary>
    public class VoiceChannelPolicy : IVoiceChannelPolicy
    {
        class Speaker
        {
            public bool transmitting;
            public double transmitStart;
            public double cooldownUntil;
            public double lastQuickChat = double.MinValue;
            public int lastPreset = -1;
            public int repeat;
        }

        readonly float cooldownSec, maxTransmitSec, quickChatGapSec;
        readonly int quickChatMaxRepeat;
        readonly Dictionary<int, Speaker> speakers = new Dictionary<int, Speaker>();

        public VoiceChannelPolicy(float cooldownSec, float maxTransmitSec, float quickChatGapSec, int quickChatMaxRepeat)
        {
            this.cooldownSec = cooldownSec;
            this.maxTransmitSec = maxTransmitSec;
            this.quickChatGapSec = quickChatGapSec;
            this.quickChatMaxRepeat = quickChatMaxRepeat;
        }

        Speaker Get(int id)
        {
            Speaker s;
            if (!speakers.TryGetValue(id, out s)) { s = new Speaker(); speakers[id] = s; }
            return s;
        }

        public bool CanTransmit(int speaker, double now, out string reason)
        {
            Speaker s = Get(speaker);
            if (s.transmitting) { reason = "이미 송신 중"; return false; }
            if (now < s.cooldownUntil) { reason = "무전 쿨다운 " + (s.cooldownUntil - now).ToString("0.0") + "초 남음"; return false; }
            reason = null;
            return true;
        }

        public void OnTransmitBegin(int speaker, double now)
        {
            Speaker s = Get(speaker);
            s.transmitting = true;
            s.transmitStart = now;
        }

        public void OnTransmitEnd(int speaker, double now)
        {
            Speaker s = Get(speaker);
            if (!s.transmitting) return;
            s.transmitting = false;
            s.cooldownUntil = now + cooldownSec;
        }

        public bool ShouldAutoEnd(int speaker, double now)
        {
            Speaker s = Get(speaker);
            return s.transmitting && now - s.transmitStart >= maxTransmitSec;
        }

        public bool CanQuickChat(int speaker, int presetId, double now, out string reason)
        {
            Speaker s = Get(speaker);
            if (now - s.lastQuickChat < quickChatGapSec) { reason = "퀵챗은 " + quickChatGapSec.ToString("0.0") + "초 간격으로 보낼 수 있습니다"; return false; }
            if (presetId == s.lastPreset && s.repeat >= quickChatMaxRepeat) { reason = "같은 대사는 연속 " + quickChatMaxRepeat + "회까지 보낼 수 있습니다"; return false; }
            reason = null;
            return true;
        }

        public void OnQuickChat(int speaker, int presetId, double now)
        {
            Speaker s = Get(speaker);
            s.repeat = presetId == s.lastPreset ? s.repeat + 1 : 1;
            s.lastPreset = presetId;
            s.lastQuickChat = now;
        }

        public bool IsTransmitting(int speaker) { return Get(speaker).transmitting; }

        public float TransmitRemaining(int speaker, double now)
        {
            Speaker s = Get(speaker);
            return s.transmitting ? (float)System.Math.Max(0.0, maxTransmitSec - (now - s.transmitStart)) : 0f;
        }

        public float CooldownRemaining(int speaker, double now)
        {
            return (float)System.Math.Max(0.0, Get(speaker).cooldownUntil - now);
        }
    }
}
