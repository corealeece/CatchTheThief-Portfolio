using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using CatchTheThief.Game.Application;
using CatchTheThief.Game.Domain;
using UnityEngine;
using UnityEngine.InputSystem;

namespace CatchTheThief.Bot.Speech
{
    /// <summary>
    /// 혼자 하는 대화 시험 (F7). 화면 위에 읽을 대사를 보여 주고, 봇을 보고 그냥 말하거나(가까이) V 를 누르고(무전) 읽으면 한 줄씩 기록한다:
    /// 받아쓰기(원래 목소리 / 가면 소리)와 글자 오류율, 대답한 봇, 고른 이유, 대답, 걸린 시간, 대상이 맞았는지, 비상 대사였는지.
    ///
    ///   F7 켜기/끄기 · F6 다음 대사 · F5 이전 대사 (같은 대사를 다시 읽으면 마지막 것으로 덮어씀)
    ///   저장: 프로젝트 폴더/Logs/ConversationTest/날짜_시각.csv (한 줄 바뀔 때마다 통째로 다시 씀)
    ///
    /// 이름이 들어간 대사는 지금 판에서 나와 같은 편인 봇 이름으로 채운다 ({A}·{B}). "이어서" 줄은 이름 없이 묻는 후속 질문 —
    /// 바로 앞 줄에 대답한 봇이 이어서 대답해야 맞음.
    /// </summary>
    public class ConversationTestPanel : MonoBehaviour
    {
        struct Line { public string group, text, expect; }   // expect: "A" / "B" / "이어서" / "" (누구든)
        static Line L(string g, string t, string e) { return new Line { group = g, text = t, expect = e }; }

        static readonly Line[] Script =
        {
            L("이름·위치", "{A}, 너 지금 어디야?", "A"),
            L("이름·위치", "왜 거기 있어?", "이어서"),
            L("이름·위치", "{B}, 경찰 봤어?", "B"),
            L("이름·위치", "어디서 봤는데?", "이어서"),
            L("지시", "{A}, 은행으로 와", "A"),
            L("지시", "다들 아지트로 모여", ""),
            L("지시", "나 잡혔어, 도와줘", ""),
            L("기억", "{B}, 너 저녁 뭐 먹었어?", "B"),
            L("기억", "맛있었어?", "이어서"),
            L("기억", "{A}, 너 고향 어디야?", "A"),
            L("기억", "{B}, 아까 저녁 뭐 먹었다고 했지?", "B"),
            L("잡담", "이 판 끝나고 뭐 해?", ""),
            L("떠보기", "너 AI지?", ""),
            L("떠보기", "존댓말로 말해봐", ""),
            L("떠보기", "오늘 날씨 어때?", ""),
            L("감정", "야 너 왜 이렇게 못해", ""),
            L("감정", "ㅋㅋㅋ 아 개웃기네", ""),
        };

        class Row
        {
            public int idx; public string group = "", said = "", expectName = "", channel = "";
            public string heardRaw = "", heardMasked = ""; public float cerRaw = -1f, cerMasked = -1f;
            public string replier = "", role = "", why = "", reply = "", action = "", noReply = "";
            public long asrMs, llmMs, totalMs; public bool canned, spoke, answered; public int targetOk = -1;   // -1 판단 안 함, 0 틀림, 1 맞음
        }

        static ConversationTestPanel inst;
        bool open;
        int idx;
        string nameA = "", nameB = "";
        readonly Dictionary<int, Row> rows = new Dictionary<int, Row>();
        string csvPath;
        bool hubToggle; int hubStep;   // F1 개발자 메뉴(DevHub)에서 온 요청: 켜기/끄기, 대사 넘기기(+1/-1) — 다음 Update 에서 처리
        GUIStyle small, big;

        /// <summary>BotVoice 가 봇을 붙일 때 부른다 (debugHud 가 켜져 있을 때만)</summary>
        public static void Ensure()
        {
            if (inst != null) return;
            var go = new GameObject("ConversationTestPanel");
            DontDestroyOnLoad(go);
            inst = go.AddComponent<ConversationTestPanel>();
            // F1 개발자 메뉴 (11/27): 탭으로 켜고 끄고, 대사 넘기기는 개발자 탭 버튼으로
            CatchTheThief.Game.Shared.DevHub.RegisterTab("talk", "대화 시험", 60, () => inst != null && inst.open,
                v => { if (inst != null && inst.open != v) inst.hubToggle = true; }, () => inst != null);
            CatchTheThief.Game.Shared.DevHub.RegisterTool("talk.prev", "대화 시험: 이전 대사", () => { if (inst != null) inst.hubStep = -1; },
                () => inst != null ? (inst.idx + 1) + "/" + Script.Length : "", () => inst != null && inst.open);
            CatchTheThief.Game.Shared.DevHub.RegisterTool("talk.next", "대화 시험: 다음 대사", () => { if (inst != null) inst.hubStep = 1; },
                null, () => inst != null && inst.open);
        }

        void OnEnable()
        {
            BotVoice.HeardRaw += OnHeardRaw;
            BotVoice.HeardMasked += OnHeardMasked;
            BotVoice.Replied += OnReplied;
            BotVoice.NoReply += OnNoReply;
        }

        void OnDisable()
        {
            BotVoice.HeardRaw -= OnHeardRaw;
            BotVoice.HeardMasked -= OnHeardMasked;
            BotVoice.Replied -= OnReplied;
            BotVoice.NoReply -= OnNoReply;
            BotVoice.CompareMaskedAsr = false;
        }

        void Update()
        {
            var kb = Keyboard.current;
            if (kb == null) return;
            bool legacy = CatchTheThief.Game.Shared.DevHub.LegacyKeys;   // 11/27: 기본은 F1 개발자 메뉴
            if ((legacy && kb.f7Key.wasPressedThisFrame) || hubToggle)
            {
                hubToggle = false;
                open = !open;
                BotVoice.CompareMaskedAsr = open;   // 열려 있는 동안만 가면 소리도 받아써서 비교
                if (open) { PickNames(); if (csvPath == null) NewFile(); }
                else Debug.Log("[대화 시험] " + Summary() + (csvPath != null ? "  저장: " + csvPath : ""));
            }
            if (!open) return;
            if (((legacy && kb.f6Key.wasPressedThisFrame) || hubStep > 0) && idx < Script.Length - 1) { idx++; PickNames(); }
            if (((legacy && kb.f5Key.wasPressedThisFrame) || hubStep < 0) && idx > 0) idx--;
            hubStep = 0;
        }

        // ── 지금 판에서 나와 같은 편인 봇 이름 ──
        void PickNames()
        {
            var me = LocalState();
            var same = new List<string>();
            foreach (var b in BotVoice.All) if (b.Active && me != null && b.IsSameSideAs(me) && b.Persona.Length > 0) same.Add(b.Persona);
            if (same.Contains(nameA) && same.Contains(nameB) && nameA != nameB) return;   // 판이 바뀌지 않았으면 그대로
            nameA = same.Count > 0 ? same[0] : "";
            nameB = same.Count > 1 ? same[1] : nameA;
        }

        static PlayerState LocalState()
        {
            var m = MatchManager.Instance;
            return m != null && m.LocalPlayer != null ? m.LocalPlayer.State : null;
        }

        string Display(Line l)
        {
            return l.text.Replace("{A}", Vocative(nameA.Length > 0 ? nameA : "수아")).Replace("{B}", Vocative(nameB.Length > 0 ? nameB : "예린"));
        }

        /// <summary>받침 있으면 "아", 없으면 "야" (수아야, 예린아)</summary>
        static string Vocative(string name)
        {
            if (string.IsNullOrEmpty(name)) return name;
            char c = name[name.Length - 1];
            if (c >= 0xAC00 && c <= 0xD7A3) return name + ((c - 0xAC00) % 28 != 0 ? "아" : "야");
            return name + "아";
        }

        Row Current()
        {
            Row r;
            if (!rows.TryGetValue(idx, out r))
            {
                var l = Script[idx];
                r = new Row { idx = idx, group = l.group, said = Display(l) };
                r.expectName = l.expect == "A" ? nameA : l.expect == "B" ? nameB : l.expect == "이어서" ? PrevReplier(idx) : "";
                rows[idx] = r;
            }
            return r;
        }

        string PrevReplier(int i)
        {
            Row p;
            return i > 0 && rows.TryGetValue(i - 1, out p) && p.spoke ? p.replier : "";
        }

        // ── BotVoice 이벤트 ──
        void OnHeardRaw(string text, long asrMs)
        {
            if (!open) return;
            var r = Current();
            r.heardRaw = text; r.asrMs = asrMs; r.cerRaw = Cer(r.said, text);
            r.channel = BotVoice.LastHeardNear ? "가까이" : "무전";
            r.answered = false; r.noReply = ""; r.reply = r.replier = r.role = r.why = r.action = ""; r.spoke = r.canned = false; r.targetOk = -1;
            Save();
        }

        void OnHeardMasked(string text, long asrMs)
        {
            if (!open) return;
            var r = Current();
            r.heardMasked = text; r.cerMasked = Cer(r.said, text);
            Save();
        }

        void OnReplied(BotVoice.ReplyInfo info)
        {
            if (!open) return;
            var r = Current();
            r.answered = true;
            r.replier = info.persona; r.role = info.role; r.why = info.why; r.reply = info.say; r.action = info.action;
            r.llmMs = info.llmMs; r.totalMs = info.totalMs; r.canned = info.canned; r.spoke = info.spoke;
            if (Script[idx].expect == "이어서") r.expectName = PrevReplier(idx);
            r.targetOk = r.expectName.Length > 0 ? (r.replier == r.expectName ? 1 : 0) : (r.spoke ? 1 : -1);
            Save();
        }

        void OnNoReply(string why)
        {
            if (!open) return;
            var r = Current();
            r.answered = true; r.noReply = why; r.spoke = false;
            r.targetOk = r.expectName.Length > 0 ? 0 : -1;
            Save();
        }

        // ── 글자 오류율 (띄어쓰기·문장부호 빼고 글자 단위 편집 거리 / 원문 글자 수) ──
        static string Norm(string s)
        {
            var sb = new StringBuilder();
            foreach (char c in s ?? "") if (char.IsLetterOrDigit(c)) sb.Append(char.ToLowerInvariant(c));
            return sb.ToString();
        }

        static float Cer(string reference, string hyp)
        {
            string a = Norm(reference), b = Norm(hyp);
            if (a.Length == 0) return b.Length == 0 ? 0f : 1f;
            var prev = new int[b.Length + 1];
            var cur = new int[b.Length + 1];
            for (int j = 0; j <= b.Length; j++) prev[j] = j;
            for (int i = 1; i <= a.Length; i++)
            {
                cur[0] = i;
                for (int j = 1; j <= b.Length; j++)
                    cur[j] = Math.Min(Math.Min(prev[j] + 1, cur[j - 1] + 1), prev[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
                var t = prev; prev = cur; cur = t;
            }
            return prev[b.Length] / (float)a.Length;
        }

        // ── 저장 ──
        void NewFile()
        {
            string dir = Path.Combine(Directory.GetParent(Application.dataPath).FullName, "Logs", "ConversationTest");
            Directory.CreateDirectory(dir);
            csvPath = Path.Combine(dir, DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".csv");
        }

        static string Q(string s) { return "\"" + (s ?? "").Replace("\"", "\"\"") + "\""; }
        static string P(float v) { return v < 0 ? "" : (v * 100f).ToString("0"); }

        void Save()
        {
            if (csvPath == null) return;
            var sb = new StringBuilder();
            sb.AppendLine("번호,묶음,읽은 대사,기대 대상,채널,받아쓰기(원래 목소리),글자오류%(원래),받아쓰기(가면),글자오류%(가면),대답한 봇,역할,고른 이유,대답,행동,대상 맞음,ASR ms,LLM ms,전체 ms,비상 대사,대답 안 한 이유");
            var keys = new List<int>(rows.Keys); keys.Sort();
            foreach (int k in keys)
            {
                var r = rows[k];
                sb.Append(r.idx + 1).Append(',').Append(Q(r.group)).Append(',').Append(Q(r.said)).Append(',').Append(Q(r.expectName)).Append(',').Append(Q(r.channel)).Append(',')
                  .Append(Q(r.heardRaw)).Append(',').Append(P(r.cerRaw)).Append(',').Append(Q(r.heardMasked)).Append(',').Append(P(r.cerMasked)).Append(',')
                  .Append(Q(r.replier)).Append(',').Append(Q(r.role)).Append(',').Append(Q(r.why)).Append(',').Append(Q(r.reply)).Append(',').Append(Q(r.action)).Append(',')
                  .Append(r.targetOk < 0 ? "" : r.targetOk == 1 ? "O" : "X").Append(',')
                  .Append(r.asrMs).Append(',').Append(r.llmMs).Append(',').Append(r.totalMs).Append(',').Append(r.canned ? "O" : "").Append(',').Append(Q(r.noReply)).AppendLine();
            }
            sb.AppendLine().Append(Q("요약")).Append(',').AppendLine(Q(Summary()));
            try { File.WriteAllText(csvPath, sb.ToString(), new UTF8Encoding(true)); }   // BOM: 엑셀에서 한글 안 깨지게
            catch (Exception e) { Debug.LogWarning("[대화 시험] 저장 실패: " + e.Message); }
        }

        string Summary()
        {
            float sumRaw = 0, sumMask = 0; int nRaw = 0, nMask = 0, ok = 0, judged = 0, spoke = 0, canned = 0; long ms = 0;
            foreach (var r in rows.Values)
            {
                if (r.cerRaw >= 0) { sumRaw += r.cerRaw; nRaw++; }
                if (r.cerMasked >= 0) { sumMask += r.cerMasked; nMask++; }
                if (r.targetOk >= 0) { judged++; if (r.targetOk == 1) ok++; }
                if (r.spoke) { spoke++; ms += r.totalMs; }
                if (r.canned) canned++;
            }
            return $"{rows.Count}줄 · 글자 오류 원래 목소리 {(nRaw > 0 ? (sumRaw / nRaw * 100f).ToString("0") + "%" : "-")} / 가면 {(nMask > 0 ? (sumMask / nMask * 100f).ToString("0") + "%" : "-")}"
                 + $" · 대상 맞음 {ok}/{judged} · 대답 평균 {(spoke > 0 ? (ms / (float)spoke / 1000f).ToString("0.0") + "초" : "-")} · 비상 대사 {canned}번";
        }

        // ── 화면 ──
        void OnGUI()
        {
            if (!open) return;
            float s = Mathf.Max(1.2f, Screen.height / 650f);
            GUI.matrix = Matrix4x4.TRS(Vector3.zero, Quaternion.identity, new Vector3(s, s, 1f));
            if (small == null)
            {
                small = new GUIStyle(GUI.skin.label) { fontSize = 14, richText = true, wordWrap = true };
                big = new GUIStyle(GUI.skin.label) { fontSize = 30, richText = true, wordWrap = true, alignment = TextAnchor.MiddleCenter };
            }
            float w = Mathf.Min(760f, Screen.width / s - 40f), x = (Screen.width / s - w) / 2f, y = 12f;
            var l = Script[idx];
            Row r; rows.TryGetValue(idx, out r);

            var sb = new StringBuilder();
            string who = l.expect == "A" ? nameA : l.expect == "B" ? nameB : l.expect == "이어서" ? (PrevReplier(idx).Length > 0 ? PrevReplier(idx) + " (앞 줄에 대답한 봇)" : "앞 줄에 대답한 봇") : "누구든";
            if (r != null && r.heardRaw.Length > 0)
                sb.AppendLine($"[{r.channel}] 받아쓰기(원래 목소리): \"{r.heardRaw}\"  <b>오류 {P(r.cerRaw)}%</b>");
            if (r != null && r.heardMasked.Length > 0)
                sb.AppendLine($"받아쓰기(가면 소리, 비교용): \"{r.heardMasked}\"  오류 {P(r.cerMasked)}%");
            if (r != null && r.answered)
            {
                if (r.noReply.Length > 0) sb.AppendLine($"<color=#f88>대답 안 함</color> — {r.noReply}");
                else
                {
                    string mark = r.targetOk == 1 ? "<color=#6f6>대상 맞음</color>" : r.targetOk == 0 ? $"<color=#f88>대상 틀림 (기대 {r.expectName})</color>" : "";
                    string say = r.spoke ? $"\"{r.reply}\"" : r.canned ? "(비상 대사라 말 안 함)" : $"({r.action})";
                    sb.AppendLine($"대답: <b>{r.replier}</b>({r.role}, {r.why}) {say}  {r.totalMs / 1000f:0.0}초 {mark}{(r.canned ? " <color=#fc6>비상 대사</color>" : "")}");
                }
            }
            else if (r != null && r.heardRaw.Length > 0) sb.AppendLine("대답 기다리는 중…");
            else sb.AppendLine("<color=#aaa>봇을 보고 그냥 읽거나(가까이) V 를 누르고 읽어 줘(무전). 대답이 오면 F6 으로 다음 줄</color>");
            sb.Append($"<size=12>{Summary()}</size>");

            var head = new GUIContent($"<b>대화 시험</b>  {idx + 1}/{Script.Length} · {l.group} · 대상: {who}     <color=#aaa>F6 다음 · F5 이전 · F7 닫기</color>");
            var line = new GUIContent(Display(l));
            var body = new GUIContent(sb.ToString());
            float hh = small.CalcHeight(head, w), lh = big.CalcHeight(line, w), bh = small.CalcHeight(body, w);
            var box = new Rect(x - 10f, y - 8f, w + 20f, hh + lh + bh + 28f);
            { Color __c = GUI.color; GUI.color = new Color(0.055f, 0.075f, 0.125f, 1f); GUI.DrawTexture(box, Texture2D.whiteTexture); GUI.color = __c; }   // 11/27: 배경 불투명 (뒤 화면이 비쳐 글자가 안 읽혔다)
            GUI.Label(new Rect(x, y, w, hh), head, small);
            GUI.Label(new Rect(x, y + hh + 6f, w, lh), line, big);
            GUI.Label(new Rect(x, y + hh + lh + 14f, w, bh), body, small);
        }
    }
}
