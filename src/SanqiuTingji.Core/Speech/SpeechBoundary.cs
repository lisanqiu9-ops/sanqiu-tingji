namespace SanqiuTingji.Speech;

/// Prefer a short pause to cutting through a syllable when continuous speech hits
/// the time limit. Look only backwards in already buffered PCM, without delaying a final.
internal static class SpeechBoundary
{
    private const int Frame = Recognizer.SampleRate / 50;
    private const int Frames = 80;

    internal static long AtPause(float[] history, long end)
    {
        const int window = Frames * Frame;
        if (end < window || history.Length < window) return end;
        Span<float> rms = stackalloc float[Frames];
        var offset = (int)((end - window) % history.Length);
        for (int i = 0; i < Frames; i++)
        {
            float power = 0;
            for (int j = 0; j < Frame; j++)
            {
                var value = history[offset];
                power += value * value;
                if (++offset == history.Length) offset = 0;
            }
            rms[i] = MathF.Sqrt(power / Frame);
        }

        Span<float> sorted = stackalloc float[Frames];
        rms.CopyTo(sorted);
        sorted.Sort();
        float voice = sorted[Frames * 4 / 5], quiet = .22f * voice;
        if (voice < .003f || rms[^1] <= quiet) return end;

        // A dip shorter than 80 ms may be a consonant. Keep enough voiced audio
        // for the next segment even if the speaker stops at the scheduled cut.
        int voiced = 0, run = 0, best = 3, back = 0;
        for (int i = Frames - 1; i >= 0; i--)
        {
            if (rms[i] <= quiet)
            {
                run++;
                continue;
            }

            // A low-energy run touching the left edge may be only the end of
            // a longer silence. Require a voiced lead-in inside the window.
            if (voiced >= 10 && run > best)
            {
                int before = 0;
                for (int j = i; j >= 0 && j > i - 4; j--)
                    if (rms[j] >= voice * .45f) before++;
                if (before >= 2)
                {
                    best = run;
                    back = Frames - (i + 1 + run / 2);
                }
            }
            if (rms[i] >= voice * .45f) voiced++;
            run = 0;
        }
        return end - back * Frame;
    }
}
