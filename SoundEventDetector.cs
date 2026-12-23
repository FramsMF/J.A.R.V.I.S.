using System;
using System.Collections.Generic;

namespace JarvisDesktop
{
    // Lightweight PCM transient detector. It does not store or transmit audio.
    // It intentionally reports only sharp impacts, not speech/music classification.
    internal sealed class SoundEventDetector
    {
        private DateTime nextAllowedUtc = DateTime.MinValue;

        public string Analyze(byte[] pcm, int sampleRate)
        {
            if (pcm == null || pcm.Length < 2 || sampleRate < 8000)
                return null;

            int frameSamples = Math.Max(80, sampleRate / 100); // 10 ms
            int totalSamples = pcm.Length / 2;
            int frames = totalSamples / frameSamples;
            if (frames < 10) return null;

            double[] levels = new double[frames];
            double sum = 0;
            for (int f = 0; f < frames; f++)
            {
                double sq = 0;
                int start = f * frameSamples;
                for (int j = 0; j < frameSamples; j++)
                {
                    short sample = BitConverter.ToInt16(pcm, (start + j) * 2);
                    sq += (double)sample * sample;
                }
                levels[f] = Math.Sqrt(sq / frameSamples);
                sum += levels[f];
            }

            double average = sum / frames;
            // Reject persistent loud audio such as music, fans and room noise.
            if (average > 1800) return null;

            List<int> impacts = new List<int>();
            for (int f = 1; f < frames - 1; f++)
            {
                double before = levels[f - 1];
                double current = levels[f];
                double after = levels[f + 1];

                if (current >= 2400 &&
                    current >= Math.Max(900, before * 3.2) &&
                    current >= Math.Max(900, after * 2.0))
                {
                    if (impacts.Count == 0 || f - impacts[impacts.Count - 1] >= 8)
                        impacts.Add(f);
                }
            }

            if (impacts.Count == 0 || DateTime.UtcNow < nextAllowedUtc)
                return null;

            // Require a clear transient well above the recording's average level.
            bool strong = false;
            foreach (int index in impacts)
                if (levels[index] >= Math.Max(3200, average * 7.0))
                    strong = true;

            if (!strong) return null;

            nextAllowedUtc = DateTime.UtcNow.AddSeconds(25);
            if (impacts.Count >= 2)
                return "Я услышал несколько резких ударов или хлопков.";
            return "Кажется, я услышал резкий стук или хлопок.";
        }
    }
}
