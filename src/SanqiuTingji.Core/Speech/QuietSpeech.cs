namespace SanqiuTingji.Speech;

/// Looks only in unclaimed microphone audio. Neither the VAD threshold nor the timing of
/// an accepted VAD segment is changed. All offsets are absolute samples in the capture ring.
internal static class QuietSpeech
{
    private const int Frame = Recognizer.SampleRate / 50;
    private const int Pause = 20; // 400 ms below the energy floor separates two candidates
    private const int MaxFrames = 300; // bound the cost of a second look to six seconds

    // An unfinished run is retained for the next poll. An evaluated run, including noise,
    // must never be offered twice. The caller fences the search at pauses and ordinary speech.
    internal static (long Start, long End)? Find(float[] history, ref long cursor, long until, bool flush)
    {
        Span<float> levels = stackalloc float[MaxFrames];
        long first = -1, last = -1;
        int active = 0;
        for (long at = cursor; at + Frame <= until; at += Frame)
        {
            int offset = (int)(at % history.Length);
            float power = 0;
            for (int j = 0; j < Frame; j++)
            {
                float value = history[offset];
                power += value * value;
                if (++offset == history.Length) offset = 0;
            }
            float rms = MathF.Sqrt(power / Frame);
            if (rms >= .0025f)
            {
                if (first < 0) first = at;
                last = at;
                active++;
            }
            if (first < 0) continue;
            int index = (int)((at - first) / Frame);
            if (index < MaxFrames) levels[index] = rms;
            if (at - last < Pause * Frame && !(flush && at + 2 * Frame > until)) continue;

            var start = Math.Max(cursor, first - 8 * Frame);
            cursor = at + Frame;
            int count = (int)((last - first) / Frame) + 1;
            // Avoid taps, long continuous noise and nearly constant fans/hum.
            if (count is >= 46 and <= MaxFrames && active >= 35 && active * 3 >= count)
            {
                var sorted = levels[..count];
                sorted.Sort();
                float high = sorted[count * 9 / 10];
                if (high >= .004f && high >= 2 * sorted[count * 15 / 100])
                    return (start, Math.Min(until, last + 11 * Frame));
            }
            first = last = -1;
            active = 0;
        }

        if (flush) cursor = until;
        else cursor = Math.Max(cursor, (first < 0 ? until : first) - 8 * Frame);
        return null;
    }

    private static string Original(Recognized r) =>
        new((r.OriginalText ?? r.Text).Where(char.IsLetterOrDigit).ToArray());

    internal static bool Plausible(Recognized r, int samples)
    {
        if (!MeetingTranscript.Allows(r) || r.Times is not { Length: >= 4 } times) return false;
        for (int i = 0; i < times.Length; i++)
            if (!float.IsFinite(times[i]) || (i > 0 && times[i] < times[i - 1])) return false;
        double duration = samples / (double)Recognizer.SampleRate;
        var t = Original(r);
        if (t.Length is < 5 or > 64 || t.Length > 10 * duration || t.Distinct().Count() < 4) return false;
        return times[0] >= 0 && times[0] <= 0.8 && times[^1] >= duration - 0.9 &&
               times[^1] <= duration + 0.1 && times[^1] - times[0] >= 0.45;
    }

    // Use raw words, never glossary replacements, to confirm an utterance. Requiring most
    // characters in order and a contiguous phrase rejects unstable guesses over background sound.
    internal static bool Agrees(Recognized first, Recognized second)
    {
        if (!MeetingTranscript.Allows(second)) return false;
        string a = Original(first), b = Original(second);
        if (a.Length is < 5 or > 64 || b.Length is < 5 or > 64) return false;
        int limit = Math.Max(a.Length, b.Length) / 4;
        if (Math.Abs(a.Length - b.Length) > limit) return false;
        Span<int> distance = stackalloc int[b.Length + 1];
        Span<int> runs = stackalloc int[b.Length + 1];
        runs.Clear();
        for (int j = 0; j <= b.Length; j++) distance[j] = j;
        int longest = 0;
        for (int i = 1; i <= a.Length; i++)
        {
            int diagonal = distance[0], run = 0;
            distance[0] = i;
            for (int j = 1; j <= b.Length; j++)
            {
                bool same = a[i - 1] == b[j - 1];
                int old = distance[j], previousRun = runs[j];
                distance[j] = same ? diagonal : 1 + Math.Min(diagonal, Math.Min(old, distance[j - 1]));
                runs[j] = same ? run + 1 : 0;
                longest = Math.Max(longest, runs[j]);
                diagonal = old;
                run = previousRun;
            }
        }
        return distance[^1] <= limit && longest >= 5;
    }
}
