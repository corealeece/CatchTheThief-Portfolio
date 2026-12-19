using System;

namespace CTT.Voice
{
    /// <summary>float PCM ↔ 16bit little-endian PCM (VOI-206), RMS 계산 (VOI-209).</summary>
    public static class Pcm16Encoder
    {
        public static void Encode(float[] src, int count, byte[] dst, int dstOffset)
        {
            for (int i = 0, o = dstOffset; i < count; i++, o += 2)
            {
                float f = src[i];
                if (f > 1f) f = 1f; else if (f < -1f) f = -1f;
                int v = (int)Math.Round(f * 32767f);
                dst[o] = (byte)v;
                dst[o + 1] = (byte)(v >> 8);
            }
        }

        /// <summary>할당 없음 — 네트워크 스레드에서 링버퍼 슬롯으로 바로 디코딩할 때 사용.</summary>
        public static void Decode(byte[] src, int srcOffset, float[] dst, int count)
        {
            for (int i = 0, o = srcOffset; i < count; i++, o += 2)
                dst[i] = (short)(src[o] | (src[o + 1] << 8)) / 32768f;
        }

        public static float Rms(float[] buf, int count)
        {
            if (count <= 0) return 0f;
            double sum = 0;
            for (int i = 0; i < count; i++) sum += buf[i] * buf[i];
            return (float)Math.Sqrt(sum / count);
        }
    }
}
