using System;
using UnityEngine;

namespace CTT.Voice
{
    /// <summary>
    /// Beatrice 2 가면 목소리 목록 (Assets/Data/Voice/Models/Beatrice).
    /// 목소리 하나 = 신경망(.onnx) + 설정(.json: 목표 음높이·블록 크기·소리 합성용 값). 둘은 항상 같이 다닌다.
    /// 게임 시작 때 슬롯마다 하나씩 무작위로 나눠 준다 (Deal).
    /// </summary>
    [CreateAssetMenu(menuName = "CTT/Beatrice Voice Library")]
    public class BeatriceVoiceLibrary : ScriptableObject
    {
        [Serializable]
        public class Entry
        {
            [Tooltip("목소리 id (파일 이름), 예: f1_YHI")] public string id;
            [Tooltip("신경망 원본: <id>.onnx.bytes (onnxruntime 이 파일 내용을 그대로 읽는다. .onnx 로 두면 Unity 가 자기 형식으로 바꿔 버림)")] public TextAsset model;
            [Tooltip("같은 이름의 .json")] public TextAsset config;

            [Tooltip("무작위 배정(Deal)에서 뺀다 — 직접 골라야만 쓰는 목소리 (예: 10ms 블록 낮은 지연판 _ll10, CPU 를 두 배쯤 쓴다). F1 개발자 메뉴에서 고른다 (11/27)")]
            public bool manualOnly;

            public bool Usable { get { return model != null && config != null && !string.IsNullOrEmpty(id); } }
        }

        public Entry[] entries = Array.Empty<Entry>();

        /// <summary>목소리 id 의 성별 — 파일 이름 규칙: f1_YHI = 여자 가면, m1_MBK = 남자 가면</summary>
        public static bool IsFemale(string id)
        {
            return !string.IsNullOrEmpty(id) && (id[0] == 'f' || id[0] == 'F');
        }

        public Entry Find(string id)
        {
            if (string.IsNullOrEmpty(id)) return null;
            foreach (var e in entries) if (e != null && e.id == id && e.Usable) return e;
            return null;
        }

        /// <summary>
        /// 슬롯마다 목소리 id 를 무작위로 나눠 준다. 목소리가 슬롯 수 이상이면 서로 겹치지 않고, 모자라면 한 바퀴 돈 뒤 다시 쓴다.
        /// 같은 seed 면 어느 PC 에서나 같은 결과 (호스트가 정한 seed 를 참가자에게 보낸다).
        /// </summary>
        public string[] Deal(int slots, int seed)
        {
            var usable = new System.Collections.Generic.List<string>();
            foreach (var e in entries) if (e != null && e.Usable && !e.manualOnly) usable.Add(e.id);
            usable.Sort(string.CompareOrdinal);   // 에셋 순서가 달라도 같은 결과
            var result = new string[Mathf.Max(0, slots)];
            if (usable.Count == 0) { for (int i = 0; i < result.Length; i++) result[i] = ""; return result; }

            var rng = new System.Random(seed);
            for (int i = usable.Count - 1; i > 0; i--)
            {
                int j = rng.Next(i + 1);
                string t = usable[i]; usable[i] = usable[j]; usable[j] = t;
            }
            for (int i = 0; i < result.Length; i++) result[i] = usable[i % usable.Count];
            return result;
        }
    }
}
