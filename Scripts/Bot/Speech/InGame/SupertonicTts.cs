using System;
using System.Collections;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;
using Unity.InferenceEngine;
using UnityEngine;

namespace CTT.Bot.Speech
{
    /// <summary>
    /// Supertonic 3 (글자 → 목소리, 44.1kHz) 를 게임 안에서 돌린다. 파이썬 supertonic 패키지(core.py)와 같은 순서:
    ///   글자 정리(NFKD, &lt;ko&gt; 표시) → ① 길이 예측 → ② 글자 인코더 → ③ 잡음에서 시작해 N 번 다듬기(flow matching) → ④ 보코더
    /// 모델 파일: Resources/SpeechAI/Supertonic (onnx 4개 + unicode_indexer.json + voice_styles/*.json). 모델 라이선스는 같은 폴더 LICENSE.txt (OpenRAIL-M).
    /// 계산은 유니티 Inference Engine 의 작업 스레드에서 돌고, 결과가 나올 때까지 프레임마다 확인만 한다 (게임이 멈추지 않게).
    /// </summary>
    public class SupertonicTts : IDisposable
    {
        public const int SampleRate = 44100;
        const int BaseChunk = 512, Compress = 6, LatentDim = 24;
        const string Dir = "SpeechAI/Supertonic/";

        Worker dp, enc, vec, voc;
        int[] indexer;
        readonly Dictionary<string, float[][]> styles = new Dictionary<string, float[][]>();   // 목소리 이름 → { style_ttl(1×50×256), style_dp(1×8×16) }
        static readonly System.Random rng = new System.Random();
        public BackendType Backend { get; private set; } = BackendType.CPU;

        public IEnumerator Load(Action<string> onError, Action<string> report = null)
        {
            string err = null;
            var names = new[] { "duration_predictor", "text_encoder", "vector_estimator", "vocoder" };
            var workers = new Worker[names.Length];
            for (int i = 0; i < names.Length; i++)
            {
                if (report != null) report("말하기 모델 불러오는 중… (" + (i + 1) + "/" + names.Length + ")");
                var req = Resources.LoadAsync<ModelAsset>(Dir + names[i]);
                yield return req;
                var asset = req.asset as ModelAsset;
                if (asset == null) { err = "모델 없음: Resources/" + Dir + names[i]; break; }
                try { workers[i] = new Worker(ModelLoader.Load(asset), Backend); }
                catch (Exception e) { err = names[i] + " 불러오기 실패: " + e.Message; break; }
                yield return null;
            }
            if (err == null)
            {
                var ta = Resources.Load<TextAsset>(Dir + "unicode_indexer");
                var list = ta != null ? MiniJson.Parse(ta.text) as List<object> : null;
                if (list == null || list.Count == 0) err = "unicode_indexer.json 없음";
                else
                {
                    indexer = new int[list.Count];
                    for (int i = 0; i < indexer.Length; i++) indexer[i] = (int)(double)list[i];
                }
            }
            if (err != null)
            {
                foreach (var w in workers) if (w != null) w.Dispose();
                onError(err);
                yield break;
            }
            dp = workers[0]; enc = workers[1]; vec = workers[2]; voc = workers[3];
        }

        float[][] Style(string voice)
        {
            float[][] s;
            if (styles.TryGetValue(voice, out s)) return s;
            var ta = Resources.Load<TextAsset>(Dir + "voice_styles/" + voice);
            var root = ta != null ? MiniJson.ParseObject(ta.text) : null;
            if (root == null) return null;
            s = new[] { Flat(MiniJson.O(root, "style_ttl")), Flat(MiniJson.O(root, "style_dp")) };
            if (s[0] == null || s[1] == null) return null;
            styles[voice] = s;
            return s;
        }

        static float[] Flat(Dictionary<string, object> d)
        {
            var data = MiniJson.L(d, "data");
            if (data == null) return null;
            var o = new List<float>(13000);
            Flatten(data, o);
            return o.ToArray();
        }

        static void Flatten(List<object> l, List<float> o)
        {
            foreach (var x in l)
            {
                var sub = x as List<object>;
                if (sub != null) Flatten(sub, o);
                else o.Add((float)(double)x);
            }
        }

        // ── 글자 정리 (core.py UnicodeProcessor._preprocess_text 와 같은 순서) ──
        static readonly string[,] Symbols =
        {
            { "–", "-" }, { "‑", "-" }, { "—", "-" }, { "¯", " " }, { "_", " " }, { "“", "\"" }, { "”", "\"" }, { "‘", "'" }, { "’", "'" }, { "´", "'" }, { "`", "'" },
            { "[", " " }, { "]", " " }, { "|", " " }, { "/", " " }, { "#", " " }, { "→", " " }, { "←", " " },
        };
        static readonly Regex Special = new Regex(@"[♥☆♡©\\]");
        static readonly Regex DupQuotes = new Regex("([\"'`])\\1+");
        static readonly Regex Spaces = new Regex(@"\s+");
        static readonly Regex Ending = new Regex("[.!?;:,'\"')\\]}…。」』】〉》›»]$");

        public string Preprocess(string text, string lang)
        {
            text = (text ?? "").Normalize(NormalizationForm.FormKD);   // 한글은 자모로 풀린다 (모델이 자모 단위로 읽음)
            for (int i = 0; i < Symbols.GetLength(0); i++) text = text.Replace(Symbols[i, 0], Symbols[i, 1]);
            text = Special.Replace(text, "");
            text = text.Replace("@", " at ").Replace("e.g.,", "for example, ").Replace("i.e.,", "that is, ");
            foreach (var p in new[] { ",", ".", "!", "?", ";", ":", "'" }) text = text.Replace(" " + p, p);
            text = DupQuotes.Replace(text, "$1");
            // 모델이 모르는 글자(이모지 등)는 뺀다
            var sb = new StringBuilder(text.Length);
            foreach (char c in text) if (c < indexer.Length && indexer[c] >= 0) sb.Append(c);
            text = Spaces.Replace(sb.ToString(), " ").Trim();
            if (!Ending.IsMatch(text)) text += ".";
            return "<" + lang + ">" + text + "</" + lang + ">";
        }

        static IEnumerator Wait(Tensor t)
        {
            t.ReadbackRequest();
            while (!t.IsReadbackRequestDone()) yield return null;
        }

        /// <summary>글자 → 소리(-1~1, 44.1kHz). 한 번에 하나씩만 부를 것 (InGameTts 가 줄을 세운다)</summary>
        public IEnumerator Run(string text, string voice, float speed, int steps, Action<float[]> onDone, Action<string> onError)
        {
            var style = Style(voice) ?? Style("M1");
            if (style == null) { onError("목소리 없음: " + voice); yield break; }
            string pre = Preprocess(text, "ko");
            int L = pre.Length;
            var ids = new int[L];
            for (int i = 0; i < L; i++) ids[i] = indexer[pre[i]];
            var maskOnes = new float[L];
            for (int i = 0; i < L; i++) maskOnes[i] = 1f;

            var disposables = new List<IDisposable>();
            Func<Tensor, Tensor> keep = t => { disposables.Add(t); return t; };
            try
            {
                var textIds = keep(new Tensor<int>(new TensorShape(1, L), ids));
                var textMask = keep(new Tensor<float>(new TensorShape(1, 1, L), maskOnes));
                var styleTtl = keep(new Tensor<float>(new TensorShape(1, 50, 256), style[0]));
                var styleDp = keep(new Tensor<float>(new TensorShape(1, 8, 16), style[1]));

                // ① 길이 예측 (초)
                dp.SetInput("text_ids", textIds); dp.SetInput("style_dp", styleDp); dp.SetInput("text_mask", textMask);
                dp.Schedule();
                yield return Wait(dp.PeekOutput());
                float dur = (dp.PeekOutput() as Tensor<float>).DownloadToArray()[0] / Mathf.Clamp(speed, 0.7f, 2f);
                if (!(dur > 0.05f) || dur > 30f) { onError("길이 예측 이상: " + dur); yield break; }

                // ② 글자 인코더
                enc.SetInput("text_ids", textIds); enc.SetInput("style_ttl", styleTtl); enc.SetInput("text_mask", textMask);
                enc.Schedule();
                yield return Wait(enc.PeekOutput());
                var textEmb = keep((enc.PeekOutput() as Tensor<float>).ReadbackAndClone());

                // ③ 잡음에서 시작해 steps 번 다듬기
                int chunk = BaseChunk * Compress;
                double wavLenF = (double)dur * SampleRate;
                int latentLen = (int)((wavLenF + chunk - 1) / chunk);
                long validLen = ((long)wavLenF + chunk - 1) / chunk;
                int dim = LatentDim * Compress;
                var noise = new float[dim * latentLen];
                var lmask = new float[latentLen];
                for (int t = 0; t < latentLen; t++) lmask[t] = t < validLen ? 1f : 0f;
                for (int c = 0; c < dim; c++)
                    for (int t = 0; t < latentLen; t++)
                        noise[c * latentLen + t] = Gauss() * lmask[t];
                var latentMask = keep(new Tensor<float>(new TensorShape(1, 1, latentLen), lmask));
                var totalStep = keep(new Tensor<float>(new TensorShape(1), new[] { (float)steps }));
                Tensor<float> xt = new Tensor<float>(new TensorShape(1, dim, latentLen), noise);
                disposables.Add(xt);
                for (int s = 0; s < steps; s++)
                {
                    var cur = keep(new Tensor<float>(new TensorShape(1), new[] { (float)s }));
                    vec.SetInput("noisy_latent", xt); vec.SetInput("text_emb", textEmb); vec.SetInput("style_ttl", styleTtl);
                    vec.SetInput("text_mask", textMask); vec.SetInput("latent_mask", latentMask);
                    vec.SetInput("current_step", cur); vec.SetInput("total_step", totalStep);
                    vec.Schedule();
                    yield return Wait(vec.PeekOutput());
                    xt = (vec.PeekOutput() as Tensor<float>).ReadbackAndClone();
                    disposables.Add(xt);
                }

                // ④ 보코더
                voc.SetInput("latent", xt);
                voc.Schedule();
                yield return Wait(voc.PeekOutput());
                var wav = (voc.PeekOutput() as Tensor<float>).DownloadToArray();
                int want = Mathf.Min(wav.Length, (int)wavLenF);
                if (want > 0 && want < wav.Length) Array.Resize(ref wav, want);
                onDone(wav);
            }
            finally
            {
                foreach (var d in disposables) d.Dispose();
            }
        }

        static float Gauss()
        {
            double u1 = 1.0 - rng.NextDouble(), u2 = rng.NextDouble();
            return (float)(Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2));
        }

        public void Dispose()
        {
            if (dp != null) dp.Dispose();
            if (enc != null) enc.Dispose();
            if (vec != null) vec.Dispose();
            if (voc != null) voc.Dispose();
            dp = enc = vec = voc = null;
        }
    }
}
