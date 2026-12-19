using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using UnityEngine;
using UnityEngine.Networking;
using Debug = UnityEngine.Debug;

namespace CatchTheThief.Bot.Speech
{
    /// <summary>
    /// SpeechAI 서버(파이썬, 127.0.0.1:8765)를 게임이 알아서 켜고 끈다. 봇은 호스트에서만 돌아가니까 호스트 PC 한 대만 켠다.
    ///
    ///   1) /health 로 이미 켜져 있는지 본다 → 켜져 있으면 그대로 쓴다 (직접 start_server.bat 으로 켠 경우 포함, 이때는 끄지도 않는다)
    ///   2) 꺼져 있으면 SpeechAI 폴더의 start_server_auto.bat 을 창 없이 실행 (conda speechai 환경, 로그 = logs/server_auto.log)
    ///   3) 1초마다 /health — 모델을 다 불러오면 Ready 이벤트 (BotVoice 가 필러를 준비하고 대답을 시작한다)
    ///   4) 끄기: 빌드는 게임 종료 때, 에디터는 Play 를 멈춰도 켜 둔 채(다음 Play 가 바로 시작) 에디터를 닫을 때. 우리가 켠 것만 끈다
    /// </summary>
    public class SpeechServerLauncher : MonoBehaviour
    {
        public enum State { Off, Checking, Starting, Ready, Failed }

        public const string Url = "http://127.0.0.1:8765";
        const string BatName = "start_server_auto.bat";
        const float StartTimeoutSec = 120f;

        public static State Current { get; private set; } = State.Off;
        public static string Status { get; private set; } = "";
        /// <summary>확인 중이거나 켜는 중 — 이때는 서버를 부르지 말고 기다린다</summary>
        public static bool Waiting { get { return Current == State.Checking || Current == State.Starting; } }
        public static event Action Ready;
        public static string LogPath { get; private set; } = "";

        static SpeechServerLauncher inst;
        static string configuredDir = "";

        /// <summary>서버가 켜져 있게 한다. 여러 번 불러도 된다 (확인·켜는 중이면 아무것도 안 함).</summary>
        public static void EnsureRunning(string serverDir = null)
        {
            if (!string.IsNullOrEmpty(serverDir)) configuredDir = serverDir;
            if (Waiting || !Application.isPlaying) return;
            if (inst == null)
            {
                var go = new GameObject("SpeechServerLauncher");
                DontDestroyOnLoad(go);
                inst = go.AddComponent<SpeechServerLauncher>();
            }
            inst.StartCoroutine(inst.Run());
        }

        IEnumerator Run()
        {
            if (CTT.Bot.Speech.SpeechBackend.InGame)
            {
                // 게임 안에서 전부 돌린다 → 켤 서버가 없다. 모델만 불러오고 "준비됨" (누가 방을 만들어도 그 PC 의 게임이 한다)
                Set(State.Starting, "게임 내 AI 준비 중…");
                yield return CTT.Bot.Speech.SpeechBackend.Warmup(s => Set(State.Starting, s));
                Set(State.Ready, CTT.Bot.Speech.SpeechBackend.Summary);
                FireReady();
                yield break;
            }
            Set(State.Checking, "AI 서버 확인 중…");
            bool up = false;
            yield return Health(ok => up = ok);
            if (up) { Set(State.Ready, "AI 서버 준비됨"); FireReady(); yield break; }

            string why;
            string dir = FindServerDir(out why);
            if (dir == null) { Set(State.Failed, why); Debug.LogWarning("[SpeechServer] " + why); yield break; }
            LogPath = Path.Combine(dir, "logs", "server_auto.log");

            int pid = LaunchedPid;
            if (pid == 0 || !Alive(pid))   // 에디터에서 전에 켠 게 아직 로딩 중이면 다시 안 켠다
            {
                pid = Launch(Path.Combine(dir, BatName), dir, out why);
                if (pid == 0) { Set(State.Failed, "서버 실행 실패: " + why); Debug.LogWarning("[SpeechServer] " + Status); yield break; }
                LaunchedPid = pid;
                Debug.Log($"[SpeechServer] 켜는 중 — {dir} (pid {pid}). 로그: {LogPath}");
            }

            float t0 = Time.realtimeSinceStartup;
            while (Time.realtimeSinceStartup - t0 < StartTimeoutSec)
            {
                Set(State.Starting, $"AI 서버 켜는 중… {Time.realtimeSinceStartup - t0:0}초 (모델 불러오는 중)");
                yield return new WaitForSecondsRealtime(1f);
                yield return Health(ok => up = ok);
                if (up)
                {
                    float sec = Time.realtimeSinceStartup - t0;
                    Set(State.Ready, $"AI 서버 준비됨 ({sec:0}초 걸림)");
                    Debug.Log("[SpeechServer] " + Status);
                    FireReady();
                    yield break;
                }
                if (!Alive(pid))
                {
                    LaunchedPid = 0;
                    Set(State.Failed, "서버가 켜지다 꺼짐 — 로그 확인: " + LogPath);
                    Debug.LogWarning("[SpeechServer] " + Status + "\n" + TailLog(12));
                    yield break;
                }
            }
            Set(State.Failed, $"{StartTimeoutSec:0}초 안에 준비 안 됨 — 로그 확인: " + LogPath);
            Debug.LogWarning("[SpeechServer] " + Status + "\n" + TailLog(12));
        }

        static void Set(State s, string status) { Current = s; Status = status; }

        static void FireReady()
        {
            var h = Ready;
            if (h == null) return;
            try { h(); } catch (Exception e) { Debug.LogException(e); }
        }

        static IEnumerator Health(Action<bool> done)
        {
            using (var req = UnityWebRequest.Get(Url + "/health"))
            {
                req.timeout = 8;   // /health 는 Ollama 확인 때문에 3초쯤 걸린다
                yield return req.SendWebRequest();
                done(req.result == UnityWebRequest.Result.Success);
            }
        }

        /// <summary>설정값 → 프로젝트(빌드) 옆 SpeechAI → Tools/SpeechAI → ../NaturalLanguage_project/Tools/SpeechAI</summary>
        static string FindServerDir(out string why)
        {
            string root = Directory.GetParent(Application.dataPath).FullName;   // 에디터: 프로젝트 폴더, 빌드: exe 가 있는 폴더
            var cands = new List<string>();
            if (!string.IsNullOrEmpty(configuredDir)) cands.Add(Path.IsPathRooted(configuredDir) ? configuredDir : Path.Combine(root, configuredDir));
            cands.Add(Path.Combine(root, "SpeechAI"));
            cands.Add(Path.Combine(root, "Tools", "SpeechAI"));
            var parent = Directory.GetParent(root);
            if (parent != null) cands.Add(Path.Combine(parent.FullName, "NaturalLanguage_project", "Tools", "SpeechAI"));
            foreach (var d in cands) if (File.Exists(Path.Combine(d, BatName))) { why = null; return d; }
            why = "SpeechAI 폴더를 못 찾음 (" + BatName + " 이 있어야 함). 찾아본 곳: " + string.Join(" / ", cands);
            return null;
        }

        static int Launch(string bat, string dir, out string err)
        {
            err = null;
            if (Application.platform != RuntimePlatform.WindowsEditor && Application.platform != RuntimePlatform.WindowsPlayer)
            { err = "윈도우에서만 자동 실행 (다른 OS 는 서버를 직접 켜기)"; return 0; }
            try
            {
                var psi = new ProcessStartInfo("cmd.exe", "/c \"\"" + bat + "\"\"")
                {
                    WorkingDirectory = dir,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden,
                };
                var p = Process.Start(psi);
                return p != null ? p.Id : 0;
            }
            catch (Exception e) { err = e.Message; return 0; }
        }

        static bool Alive(int pid)
        {
            if (pid == 0) return false;
            try { var p = Process.GetProcessById(pid); return !p.HasExited; }
            catch { return false; }
        }

        static string TailLog(int lines)
        {
            try
            {
                if (string.IsNullOrEmpty(LogPath) || !File.Exists(LogPath)) return "(로그 없음)";
                string[] all;
                using (var fs = new FileStream(LogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var sr = new StreamReader(fs)) all = sr.ReadToEnd().Split('\n');
                int from = Math.Max(0, all.Length - lines);
                return string.Join("\n", all, from, all.Length - from);
            }
            catch (Exception e) { return "(로그 못 읽음: " + e.Message + ")"; }
        }

        /// <summary>우리가 켠 서버만 끈다 (cmd 와 그 아래 python 까지)</summary>
        public static void StopIfOurs()
        {
            int pid = LaunchedPid;
            LaunchedPid = 0;
            if (pid == 0 || !Alive(pid)) return;
            try
            {
                var k = Process.Start(new ProcessStartInfo("taskkill", $"/PID {pid} /T /F") { UseShellExecute = false, CreateNoWindow = true });
                if (k != null) k.WaitForExit(3000);
                Debug.Log($"[SpeechServer] 끔 (pid {pid})");
            }
            catch (Exception e) { Debug.LogWarning("[SpeechServer] 끄기 실패: " + e.Message); }
            Set(State.Off, "AI 서버 꺼짐");
        }

        // 켠 프로세스 번호. 에디터에서는 스크립트가 다시 컴파일돼도 기억하도록 SessionState 에 (에디터를 닫으면 사라짐)
#if UNITY_EDITOR
        const string PidKey = "CatchTheThief.SpeechServerPid";
        static int LaunchedPid { get { return UnityEditor.SessionState.GetInt(PidKey, 0); } set { UnityEditor.SessionState.SetInt(PidKey, value); } }

        [UnityEditor.InitializeOnLoadMethod]
        static void HookEditorQuit()
        {
            UnityEditor.EditorApplication.quitting -= StopIfOurs;
            UnityEditor.EditorApplication.quitting += StopIfOurs;
        }

        [UnityEditor.MenuItem("CatchTheThief/SpeechAI 서버/끄기 (게임이 켠 것만)")]
        static void MenuStop() { StopIfOurs(); }

        [UnityEditor.MenuItem("CatchTheThief/SpeechAI 서버/로그 열기")]
        static void MenuLog()
        {
            string why;
            string dir = FindServerDir(out why);
            if (dir == null) { Debug.LogWarning("[SpeechServer] " + why); return; }
            string log = Path.Combine(dir, "logs", "server_auto.log");
            if (File.Exists(log)) UnityEditor.EditorUtility.OpenWithDefaultApp(log);
            else Debug.Log("[SpeechServer] 아직 로그 없음: " + log);
        }
#else
        static int launchedPid;
        static int LaunchedPid { get { return launchedPid; } set { launchedPid = value; } }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        static void HookPlayerQuit() { Application.quitting += StopIfOurs; }
#endif
    }
}
