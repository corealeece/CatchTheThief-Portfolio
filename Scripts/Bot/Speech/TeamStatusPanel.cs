using System.Collections.Generic;
using System.Text;
using CatchTheThief.Game.Application;
using CatchTheThief.Game.Domain;
using CatchTheThief.Game.Input;
using CatchTheThief.Game.Shared;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UI;

namespace CatchTheThief.Bot.Speech
{
    /// <summary>
    /// U: 팀원 상황 패널 (11/18) — 행동 AI 와 발화 AI 가 연결돼 돌아가는지 게임 중에 바로 본다. 미니맵 아래 오른쪽.
    ///   팀원마다: 이름·역할·상태·장물 / 위치(구역 기준)·나와의 거리와 방향 / 행동 AI 가 지금 고른 행동 /
    ///             말로 받은 지시와 진행(가는 중·도착·막힘·남은 시간) / 마지막으로 한 말·지금 말 상태
    ///   맨 위: 마지막으로 알아들은 지시 ("예린아 이리 와" → 이리 와 · 예린)
    /// 확인용이라 잠입 경찰도 그대로 표시한다. BotDirector 가 봇을 붙일 때 만든다.
    /// </summary>
    public class TeamStatusPanel : MonoBehaviour
    {
        static TeamStatusPanel inst;
        public static bool Visible { get; private set; }

        public static void Ensure()
        {
            if (inst != null) return;
            inst = new GameObject("TeamStatusPanel").AddComponent<TeamStatusPanel>();
            // F1 개발자 메뉴 (11/27)
            CatchTheThief.Game.Shared.DevHub.RegisterTab("team", "팀 상황", 50, () => inst != null && Visible,
                v => { Visible = v; if (inst != null && inst.root != null) { inst.root.gameObject.SetActive(v); inst.nextRefresh = 0f; } },
                () => inst != null);
        }

        const float X = 1466f, Y = 318f, W = 430f, HeadH = 76f, RowH = 116f, Pad = 14f;
        const int MaxRows = 4;

        Canvas canvas;
        RectTransform root, panel;
        Text header, lastOrder, empty;
        readonly Text[] rows = new Text[MaxRows];
        float nextRefresh;

        void Awake()
        {
            canvas = UIFactory.CreateCanvas("TeamStatusCanvas", 12, transform);
            root = UIFactory.Rect(canvas.transform, "Root", 0f, 0f, 1f, 1f);
            panel = UIFactory.Element(root, "TeamPanel", new Vector2(1f, 1f), X, Y, W, HeadH + RowH);
            var frame = UIFactory.Panel(panel, "Frame", Color.white, 0f, 0f, 1f, 1f, -40f, -40f, 40f, 40f);   // 그림 여백 40px (그림자 포함)
            frame.sprite = HudArt.Get("panel_dark");
            frame.type = Image.Type.Sliced;
            frame.raycastTarget = false;
            header = UIFactory.Txt(panel, "Header", "", UIFactory.FontHead, 22, UIFactory.V2Tape, TextAnchor.UpperLeft, Pad + 4f, 10f, W - 2f * Pad, 28f);
            lastOrder = UIFactory.Txt(panel, "LastOrder", "", UIFactory.FontHead, 15, UIFactory.V2Muted, TextAnchor.UpperLeft, Pad + 4f, 42f, W - 2f * Pad, 22f);
            empty = UIFactory.Txt(panel, "Empty", "", UIFactory.FontHead, 17, UIFactory.V2Muted, TextAnchor.UpperLeft, Pad + 4f, HeadH + 6f, W - 2f * Pad, 60f);
            for (int i = 0; i < MaxRows; i++)
                rows[i] = UIFactory.Txt(panel, "Row" + i, "", UIFactory.FontHead, 16, UIFactory.V2Text, TextAnchor.UpperLeft, Pad + 4f, HeadH + i * RowH, W - 2f * Pad, RowH - 6f);
            root.gameObject.SetActive(Visible);
        }

        void OnDestroy() { if (inst == this) inst = null; }

        void Update()
        {
            var kb = Keyboard.current;
            if (CatchTheThief.Game.Shared.DevHub.LegacyKeys && kb != null && kb.uKey.wasPressedThisFrame && !InputGate.Blocked)   // 11/27: 기본은 F1 개발자 메뉴의 팀 상황 탭
            {
                Visible = !Visible;
                root.gameObject.SetActive(Visible);
                nextRefresh = 0f;
            }
            if (!Visible || Time.unscaledTime < nextRefresh) return;
            nextRefresh = Time.unscaledTime + 0.25f;
            Refresh();
        }

        void Refresh()
        {
            var m = MatchManager.Instance;
            var me = m != null ? m.LocalPlayer : null;
            if (me == null || me.State == null) return;

            var mates = new List<PlayerController>();
            foreach (var pc in m.Controllers)
                if (pc != null && pc != me && pc.State != null && pc.State.ActsAsThief == me.State.ActsAsThief) mates.Add(pc);

            header.text = $"팀원 상황 <size=15><color=#A9B2C3>· {(me.State.ActsAsThief ? "도둑 편" : "경찰 편")} {mates.Count}명 · U 닫기</color></size>";
            float ago = Time.realtimeSinceStartup - BotVoice.LastOrderAt;
            lastOrder.text = string.IsNullOrEmpty(BotVoice.LastOrder) || ago > 120f
                ? "마지막 지시: 없음 — V 누르고 \"예린아 이리 와\"처럼 말해 보세요"
                : $"마지막 지시 <color=#FFC72C>{Mathf.RoundToInt(ago)}초 전</color>: {Clip(BotVoice.LastOrder, 40)}";

            empty.text = mates.Count == 0 ? "같은 편 팀원이 없어요.\n(경찰은 혼자예요 — 도둑으로 하려면 Local Role = Thief 또는 F2)" : "";
            int n = Mathf.Min(mates.Count, MaxRows);
            for (int i = 0; i < MaxRows; i++) rows[i].text = i < n ? Row(mates[i], me) : "";

            // 패널 높이를 팀원 수에 맞춘다 (Element 는 가운데 기준이라 위치도 다시)
            float h = HeadH + Mathf.Max(1, n) * RowH;
            panel.sizeDelta = new Vector2(W, h);
            panel.anchoredPosition = new Vector2(X + W * 0.5f - 1920f, (1080f - (Y + h * 0.5f)) - 1080f);
        }

        static string Row(PlayerController pc, PlayerController me)
        {
            var s = pc.State;
            var bc = pc.GetComponent<BotClient>();
            var ctx = bc != null ? bc.Context : null;
            var bv = BotVoice.For(s.slot);
            var sb = new StringBuilder();

            // 1) 이름 · 역할 · 상태 · 장물 · 거리/방향
            string name = bv != null && !string.IsNullOrEmpty(bv.Persona) ? bv.Persona : "슬롯 " + s.slot;
            string role = s.role == Role.Undercover && !s.revealed ? "도둑<color=#9B6BFF>(잠입경찰)</color>" : s.ActsAsThief ? "도둑" : "경찰";
            string who = s.isBot ? "" : " <color=#4CD964>사람</color>";
            Color team = s.ActsAsThief ? UIFactory.V2Thief2 : UIFactory.V2Police2;
            Vector3 d = pc.transform.position - me.transform.position; d.y = 0f;
            sb.Append($"<b><color=#{ColorUtility.ToHtmlStringRGB(team)}>{name}</color></b>{who}  <size=14>{role} · {Cond(s)}{(s.carried.Count > 0 ? " · 장물 " + s.carried.Count : "")}</size>");
            sb.Append($"  <color=#FFC72C>{Dir(me.transform, d)} {Mathf.RoundToInt(d.magnitude)}m</color>\n");

            // 2) 위치
            sb.Append("<color=#A9B2C3>위치</color> ").Append(BotVoice.PlaceOf(pc.transform.position)).Append('\n');

            // 3) 행동 AI 가 지금 고른 행동 (그대로) + 사람 말로
            if (ctx != null)
            {
                string doing = BotVoice.DoingOf(ctx);
                sb.Append("<color=#A9B2C3>행동</color> ").Append(Clip(ctx.Activity, 22));
                if (doing.Length > 0) sb.Append(" <color=#7A8291>(").Append(Clip(doing, 18)).Append(")</color>");
                sb.Append('\n');
            }
            else sb.Append("<color=#A9B2C3>행동</color> <color=#7A8291>사람이 조작 중</color>\n");

            // 4) 말로 받은 지시 (발화 AI → 행동 AI)
            var o = ctx != null ? ctx.Order : null;
            if (o != null && o.failed && !o.reported) sb.Append("<color=#FF8A7A>지시</color> 길이 막혀서 포기\n");
            else if (o != null && o.Active(ctx.Now))
            {
                string state = o.Arrived ? "<color=#4CD964>도착 ✓</color>" : o.Doing();
                sb.Append($"<color=#FFC72C>지시</color> {state} <color=#7A8291>· {Mathf.CeilToInt(o.until - ctx.Now)}초 남음</color>\n");
            }
            else sb.Append("<color=#5A6273>지시 없음</color>\n");

            // 5) 말 (발화 AI)
            string sayState = bv != null ? bv.SpeechState : "";
            string line; float ago; bool nearLine;
            if (sayState.Length > 0) sb.Append($"<color=#A9B2C3>말</color> <color=#BFE3FF>{sayState}…</color>");
            else if (BotVoice.LastLine(s.slot, out line, out ago, out nearLine) && ago < 90f)
                sb.Append($"<color=#A9B2C3>말</color> \"{Clip(line, 20)}\" <color=#7A8291>{Mathf.RoundToInt(ago)}초 전 · {(nearLine ? "가까이" : "무전")}</color>");
            else sb.Append("<color=#5A6273>말 없음</color>");
            return sb.ToString();
        }

        static string Cond(PlayerState s)
        {
            switch (s.condition)
            {
                case PlayerCondition.Normal: return "정상";
                case PlayerCondition.Downed: return "<color=#FF8A7A>쓰러짐</color>";
                case PlayerCondition.Cuffed: return "<color=#FF8A7A>수갑</color>";
                case PlayerCondition.Jailed: return "<color=#FF8A7A>수감</color>";
                case PlayerCondition.Stunned: return "<color=#FF8A7A>기절</color>";
            }
            return s.condition.ToString();
        }

        /// <summary>내가 보는 방향 기준 8방향 (앞 / 오른쪽 앞 / 오른쪽 …)</summary>
        static string Dir(Transform me, Vector3 d)
        {
            if (d.sqrMagnitude < 4f) return "바로 옆";
            Vector3 f = me.forward; f.y = 0f;
            float a = Vector3.SignedAngle(f, d, Vector3.up);   // + = 오른쪽
            string[] names = { "앞", "오른쪽 앞", "오른쪽", "오른쪽 뒤", "뒤", "왼쪽 뒤", "왼쪽", "왼쪽 앞" };
            int i = Mathf.RoundToInt(((a + 360f) % 360f) / 45f) % 8;
            return names[i];
        }

        static string Clip(string s, int max)
        {
            if (string.IsNullOrEmpty(s)) return "";
            return s.Length > max ? s.Substring(0, max) + "…" : s;
        }
    }
}
