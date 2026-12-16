namespace SanqiuTingji.Speech;

/// Recover low-level speech before a VAD trigger from the existing, per-channel PCM ring.
/// The audio clock stays absolute. The last committed sample also fences off pauses and cuts.
internal static class SpeechOnset
{
    private const int Frame = Recognizer.SampleRate / 50; // 20 ms
    private const int MaxFrames = 60;
    private const int Guard = 10 * Frame;

    public static float[] Restore(float[] history, long fed, long consumed, ref long start, float[] samples)
    {
        var oldest = Math.Max(consumed, fed - history.Length);
        if (start <= oldest || samples.Length == 0) return samples;
        var available = (int)Math.Min(MaxFrames * Frame, start - oldest);
        var count = available / Frame;
        Span<float> levels = stackalloc float[MaxFrames];
        for (int i = 0; i < count; i++)
        {
            var at = (int)((start - (count - i) * Frame) % history.Length);
            float power = 0;
            for (int j = 0; j < Frame; j++)
            {
                var value = history[at];
                power += value * value;
                if (++at == history.Length) at = 0;
            }
            levels[i] = MathF.Sqrt(power / Frame);
        }

        // A short guard covers an abrupt onset. Only reach farther back for sustained
        // energy above the local floor, so a click or constant fan doesn't pull in a long gap.
        var take = Math.Min(Guard, available);
        if (count > Guard / Frame)
        {
            Span<float> sorted = stackalloc float[MaxFrames];
            levels[..count].CopyTo(sorted);
            sorted[..count].Sort();
            var threshold = MathF.Max(.0018f, 2 * sorted[count / 5]);
            int run = 0;
            for (int i = 0; i < count; i++)
            {
                run = levels[i] >= threshold ? run + 1 : 0;
                if (run < 3) continue;
                take = Math.Min(available, (count - i + 2) * Frame + Guard);
                break;
            }
        }

        start -= take;
        var result = new float[take + samples.Length];
        var first = (int)(start % history.Length);
        var length = Math.Min(take, history.Length - first);
        Array.Copy(history, first, result, 0, length);
        Array.Copy(history, 0, result, length, take - length);
        samples.CopyTo(result, take);
        return result;
    }
}
