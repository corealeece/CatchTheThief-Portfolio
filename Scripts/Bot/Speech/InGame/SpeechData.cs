using System.Collections.Generic;
using UnityEngine;

namespace CTT.Bot.Speech
{
    /// <summary>
    /// 프롬프트·가디언 규칙·페르소나 카드. Resources/SpeechAI/speech_data.json 에서 읽는다.
    /// 그 파일은 파이썬 SpeechAI(server.py, guardian.py, persona_memory.py, game_lexicon.py)에서 그대로 뽑은 것이라 글자가 똑같다.
    /// 대사 규칙을 고치려면 그 json 을 고치면 된다 (코드 수정 없음).
    /// </summary>
    public static class SpeechData
    {
        static Dictionary<string, object> root;
        static readonly Dictionary<string, Dictionary<string, object>> cards = new Dictionary<string, Dictionary<string, object>>();
        public static string LoadError { get; private set; } = "";

        public static Dictionary<string, object> Root
        {
            get
            {
                if (root != null) return root;
                var ta = Resources.Load<TextAsset>("SpeechAI/speech_data");
                root = ta != null ? MiniJson.ParseObject(ta.text) : null;
                if (root == null)
                {
                    LoadError = ta == null ? "Resources/SpeechAI/speech_data.json 없음" : "speech_data.json 형식 오류";
                    Debug.LogError("[SpeechData] " + LoadError);
                    root = new Dictionary<string, object>();
                }
                var ps = MiniJson.L(root, "personas");
                if (ps != null)
                    foreach (var p in ps)
                    {
                        var c = p as Dictionary<string, object>;
                        if (c != null) cards[MiniJson.S(c, "id")] = c;
                    }
                return root;
            }
        }

        public static string Text(string key) { return MiniJson.S(Root, key); }
        public static List<string> List(string key) { return MiniJson.Strings(Root, key); }
        public static Dictionary<string, object> Map(string key) { return MiniJson.O(Root, key) ?? new Dictionary<string, object>(); }
        public static int Int(string key, int def) { return (int)MiniJson.N(Root, key, def); }

        public static Dictionary<string, object> Card(string personaId)
        {
            var r = Root;
            Dictionary<string, object> c;
            return r != null && !string.IsNullOrEmpty(personaId) && cards.TryGetValue(personaId, out c) ? c : null;
        }

        public static IEnumerable<string> PersonaIds { get { var r = Root; return cards.Keys; } }

        /// <summary>에디터에서 json 을 고친 뒤 다시 읽기</summary>
        public static void Reload() { root = null; cards.Clear(); }
    }
}
