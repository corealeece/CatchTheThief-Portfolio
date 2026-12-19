using System;
using Unity.InferenceEngine;
using UnityEngine;

namespace CTT.Voice
{
    /// <summary>
    /// 목소리 가면 목록 — 팀원이 만든 LLVC 모델들 (Assets/Data/Models/VoiceMasks).
    /// 가면(mask) 하나에 화자 2명씩: male1~3, female1~3. 화자마다 ONNX 1개 + 목표 음높이(target_f0).
    /// 이 모델들은 음높이를 학습하지 않았으므로, 넣기 전에 마이크 소리를 target_f0 근처로 피치 이동해야 한다
    /// (VoiceSystem.llvcPitchMode). 값은 각 화자 .json 에서 가져온 것.
    /// </summary>
    [CreateAssetMenu(menuName = "CTT/Voice Mask Library")]
    public class VoiceMaskLibrary : ScriptableObject
    {
        [Serializable]
        public class Entry
        {
            [Tooltip("화자 id (파일 이름), 예: f1_YHI")] public string id;
            [Tooltip("가면 이름, 예: female1")] public string mask;
            public ModelAsset model;
            [Tooltip("이 목소리의 평균 음높이 (Hz) — 피치 이동 목표")] public float targetF0;
        }

        public Entry[] entries = Array.Empty<Entry>();

        public Entry Find(string id)
        {
            if (string.IsNullOrEmpty(id)) return null;
            foreach (var e in entries) if (e != null && e.id == id) return e;
            foreach (var e in entries) if (e != null && e.mask == id) return e; // 가면 이름으로도 찾기 (첫 화자)
            return null;
        }
    }
}
