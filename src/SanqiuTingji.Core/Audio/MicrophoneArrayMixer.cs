namespace SanqiuTingji.Audio;

/// Per-device microphone selection. Files and loopback may carry unrelated
/// programme channels, so they retain their separate, stateless downmix.
internal sealed class MicrophoneArrayMixer
{
    private readonly int rate;
    private readonly NoiseFloorTracker[] noise;
    private int primary = -1;
    private int pending = -1;
    private int pendingFrames;

    public MicrophoneArrayMixer(int sampleRate, int channels)
    {
        if (channels is < 3 or > 8) throw new ArgumentOutOfRangeException(nameof(channels));
        rate = sampleRate;
        noise = Enumerable.Range(0, channels).Select(_ => new NoiseFloorTracker()).ToArray();
    }

    public float[] Mix(float[] input, int frames)
    {
        var channels = noise.Length;
        var output = new float[frames];
        if (frames == 0) return output;

        Span<double> energy = stackalloc double[channels];
        Span<float> rms = stackalloc float[channels];
        Span<float> score = stackalloc float[channels];
        Span<float> support = stackalloc float[channels];
        Span<float> similarity = stackalloc float[channels * channels];
        support.Clear();
        for (int a = 0; a < channels; a++)
        {
            double power = 0;
            for (int i = a; i < input.Length; i += channels) power += input[i] * input[i];
            energy[a] = power;
            rms[a] = (float)Math.Sqrt(power / frames);
            noise[a].Update(rms[a], frames / (float)rate);
            // A sustained background level shouldn't outrank a quieter, clearer voice.
            var contrast = rms[a] / noise[a].Floor;
            score[a] = rms[a] * Math.Clamp(contrast / 3, .3f, 1f);
            for (int b = 0; b < a; b++)
            {
                float corr = 0;
                if (Math.Min(rms[a], rms[b]) > NoiseFloorTracker.MinTrackedLevel)
                {
                    double dot = 0;
                    for (int i = 0; i < input.Length; i += channels) dot += input[i + a] * input[i + b];
                    // Keep the unrounded energies. Rounding to float RMS first can
                    // change even two identical copies of a digital input.
                    corr = (float)(dot / Math.Sqrt(energy[a] * energy[b]));
                }
                similarity[a * channels + b] = similarity[b * channels + a] = corr;
                if (corr < .65f) continue;
                // Prefer a signal that reaches more than one mic over an isolated impact.
                var match = corr * Math.Min(rms[a], rms[b]) / Math.Max(rms[a], rms[b]);
                support[a] = Math.Max(support[a], match);
                support[b] = Math.Max(support[b], match);
            }
        }

        int best = 0;
        for (int c = 0; c < channels; c++)
        {
            score[c] *= 1 + 3 * support[c];
            if (score[c] > score[best]) best = c;
        }
        if (rms[best] <= NoiseFloorTracker.MinTrackedLevel)
        {
            pending = primary = -1;
            // Below the tracking threshold pass through the strongest input unmodified.
            for (int f = 0; f < frames; f++) output[f] = input[f * channels + best];
            return output;
        }

        // Don't lose a quiet onset after an isolated impact. A dead channel or
        // clear agreement elsewhere can bypass the usual 100 ms switch delay.
        if (primary < 0 || rms[primary] <= NoiseFloorTracker.MinTrackedLevel ||
            (support[primary] == 0 && support[best] >= .75f && score[best] > 2 * score[primary]))
            primary = best;
        if (score[best] > score[primary] * 1.4f)
        {
            pendingFrames = best == pending ? pendingFrames + frames : frames;
            pending = best;
            // If only one mic hears a new voice, the previous primary may
            // just be a fan. Keep rejecting isolated clicks, but switch faster
            // when the primary is near its floor and the candidate rises clearly.
            bool onset = support[primary] == 0 && rms[primary] <= 2 * noise[primary].Floor &&
                         rms[best] >= 3 * noise[best].Floor;
            if (pendingFrames >= rate / (onset ? 25 : 10)) { primary = best; pending = -1; }
        }
        else pending = -1;

        // Only blend closely matching, in-phase channels. The primary always has
        // full weight; quiet references and inverted copies cannot attenuate it.
        float total = 0;
        for (int c = 0; c < channels; c++)
        {
            var weight = 1f;
            if (c != primary)
            {
                var corr = similarity[primary * channels + c];
                if (corr < .85f || rms[c] < .5f * rms[primary]) continue;
                weight = Math.Min(1f, score[c] / score[primary]) * corr;
            }
            total += weight;
            for (int f = 0; f < frames; f++) output[f] += input[f * channels + c] * weight;
        }
        if (total != 1) for (int f = 0; f < frames; f++) output[f] /= total;
        return output;
    }
}
