using System;
using System.Collections.Generic;

namespace CTT.Voice
{
    public enum DenyReason
    {
        None,
        NotInitialized,
        NotConnected,
        AlreadyTransmitting,
        Cooldown,
        QuickChatTooFast,
        Busy,
    }

    /// <summary>
    /// 무전 채널 정책 (VOI-106~109, BOT-217) — 사람과 봇이 같은 객체·같은 규칙을 통과한다.
    /// 봇 전용 규칙을 따로 두면 그 차이 자체가 판별 단서가 되기 때문이다.
    ///  · 1회 송신 최대 8초 — 도달하면 자동 종료 (VOI-107)
    ///  · 송신 종료 후 15초 쿨다운 (VOI-106)
    ///  · 퀵챗은 무전 쿨다운과 무관, 최소 간격 0.5초 (VOI-108)
    /// 시간은 호출자가 넘겨준다(초 단위) — 테스트에서 시계를 주입할 수 있게.
    /// </summary>
    public sealed class VoiceChannelPolicy
    {
        public float CooldownSec { get; }
        public float MaxTransmitSec { get; }
        public float QuickChatMinGapSec { get; }

        sealed class State
        {
            public double cooldownUntil = double.MinValue;
            public double txStart = -1;
            public double lastQuick = double.MinValue;
        }

        readonly Dictionary<int, State> _states = new Dictionary<int, State>();

        public VoiceChannelPolicy(float cooldownSec, float maxTransmitSec, float quickChatMinGapSec)
        {
            CooldownSec = cooldownSec;
            MaxTransmitSec = maxTransmitSec;
            QuickChatMinGapSec = quickChatMinGapSec;
        }

        State Get(int speaker)
        {
            if (!_states.TryGetValue(speaker, out var s)) _states[speaker] = s = new State();
            return s;
        }

        public bool CanTransmit(int speaker, double now, out DenyReason reason, out float remainSec)
        {
            var s = Get(speaker);
            if (s.txStart >= 0) { reason = DenyReason.AlreadyTransmitting; remainSec = 0; return false; }
            if (now < s.cooldownUntil) { reason = DenyReason.Cooldown; remainSec = (float)(s.cooldownUntil - now); return false; }
            reason = DenyReason.None; remainSec = 0;
            return true;
        }

        public void OnTransmitBegin(int speaker, double now) => Get(speaker).txStart = now;

        public void OnTransmitEnd(int speaker, double now)
        {
            var s = Get(speaker);
            if (s.txStart < 0) return;
            s.txStart = -1;
            s.cooldownUntil = now + CooldownSec;
        }

        public bool IsTransmitting(int speaker) => Get(speaker).txStart >= 0;

        public bool ShouldAutoEnd(int speaker, double now)
        {
            var s = Get(speaker);
            return s.txStart >= 0 && now - s.txStart >= MaxTransmitSec;
        }

        public float TransmitRemaining(int speaker, double now)
        {
            var s = Get(speaker);
            return s.txStart < 0 ? 0f : Math.Max(0f, (float)(MaxTransmitSec - (now - s.txStart)));
        }

        public float CooldownRemaining(int speaker, double now) => Math.Max(0f, (float)(Get(speaker).cooldownUntil - now));

        public bool CanQuickChat(int speaker, double now, out float remainSec)
        {
            double next = Get(speaker).lastQuick + QuickChatMinGapSec;
            remainSec = Math.Max(0f, (float)(next - now));
            return now >= next;
        }

        public void OnQuickChat(int speaker, double now) => Get(speaker).lastQuick = now;
    }
}
