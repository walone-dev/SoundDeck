using System;

namespace SoundDeck.Audio.Decoders
{
    public sealed class DecodedAudioBuffer
    {
        public float[] Samples { get; private set; }
        public int SampleRate { get; private set; }
        public int Channels { get; private set; }
        public int FrameCount { get; private set; }
        public double DurationSeconds { get; private set; }

        public DecodedAudioBuffer(float[] samples, int sampleRate, int channels)
        {
            if (samples == null)
            {
                throw new ArgumentNullException("samples");
            }
            if (sampleRate <= 0 || channels <= 0)
            {
                throw new ArgumentOutOfRangeException("sampleRate", "Sample rate and channels must be positive.");
            }
            Samples = samples;
            SampleRate = sampleRate;
            Channels = channels;
            FrameCount = samples.Length / channels;
            DurationSeconds = FrameCount / (double)sampleRate;
        }
    }

    public interface IAudioDecoder
    {
        bool CanDecode(string filePath);
        double ProbeDurationSeconds(string filePath);
        DecodedAudioBuffer Decode(string filePath);
    }

    public static class AudioResampler
    {
        /// <summary>
        /// Reads and resamples frames from a source DecodedAudioBuffer at a fractional frame cursor
        /// into an interleaved destination buffer, mixing additively with per-channel gain.
        /// </summary>
        public static void MixResampledFrame(
            DecodedAudioBuffer source,
            double sourceFramePos,
            int dstChannels,
            float gain,
            float[] dstBuffer,
            int dstOffset)
        {
            int maxFrame = source.FrameCount - 1;
            if (maxFrame < 0 || double.IsNaN(sourceFramePos) || double.IsInfinity(sourceFramePos) || float.IsNaN(gain) || float.IsInfinity(gain))
            {
                return;
            }

            double clampedPos = sourceFramePos < 0.0 ? 0.0 : (sourceFramePos > maxFrame ? (double)maxFrame : sourceFramePos);
            int f0 = (int)clampedPos;
            int f1 = f0 < maxFrame ? f0 + 1 : f0;
            float frac = (float)(clampedPos - f0);
            if (frac < 0f) frac = 0f;
            if (frac > 1f) frac = 1f;

            int srcCh = source.Channels;
            float[] s = source.Samples;
            int base0 = f0 * srcCh;
            int base1 = f1 * srcCh;

            if (srcCh == 1 && dstChannels >= 2)
            {
                float v = (s[base0] + (s[base1] - s[base0]) * frac) * gain;
                dstBuffer[dstOffset] += v;
                dstBuffer[dstOffset + 1] += v;
            }
            else if (srcCh >= 2 && dstChannels == 1)
            {
                float sum = 0f;
                for (int c = 0; c < srcCh; c++)
                {
                    sum += s[base0 + c] + (s[base1 + c] - s[base0 + c]) * frac;
                }
                dstBuffer[dstOffset] += (sum / srcCh) * gain;
            }
            else if (srcCh == 2 && dstChannels == 2)
            {
                float l = s[base0] + (s[base1] - s[base0]) * frac;
                float r = s[base0 + 1] + (s[base1 + 1] - s[base0 + 1]) * frac;
                dstBuffer[dstOffset] += l * gain;
                dstBuffer[dstOffset + 1] += r * gain;
            }
            else if (srcCh >= 6 && dstChannels == 2)
            {
                // Standard ITU 5.1/7.1 downmix (FL, FR, C, LFE, RL, RR): preserve Center (dialogue) and surrounds
                float fl = s[base0] + (s[base1] - s[base0]) * frac;
                float fr = s[base0 + 1] + (s[base1 + 1] - s[base0 + 1]) * frac;
                float fc = s[base0 + 2] + (s[base1 + 2] - s[base0 + 2]) * frac;
                float rl = s[base0 + 4] + (s[base1 + 4] - s[base0 + 4]) * frac;
                float rr = s[base0 + 5] + (s[base1 + 5] - s[base0 + 5]) * frac;
                const float norm = 0.5858f; // 1 / (1 + 0.707)
                dstBuffer[dstOffset] += (fl + 0.7071f * fc + 0.5f * rl) * norm * gain;
                dstBuffer[dstOffset + 1] += (fr + 0.7071f * fc + 0.5f * rr) * norm * gain;
            }
            else
            {
                int copyCh = Math.Min(srcCh, dstChannels);
                for (int c = 0; c < copyCh; c++)
                {
                    float v = s[base0 + c] + (s[base1 + c] - s[base0 + c]) * frac;
                    dstBuffer[dstOffset + c] += v * gain;
                }
            }
        }
    }
}
