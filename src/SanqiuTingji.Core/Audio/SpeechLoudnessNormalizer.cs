namespace SanqiuTingji.Audio;

/// Tracks ambient room noise floor relative to incoming 20 ms RMS levels without modifying audio.
/// Allows distinguishing quiet far-field speech from steady AC/fan hum better than a fixed threshold.
public sealed class NoiseFloorTracker
{
    public const float MinTrackedLevel = 1e-5f;
    public const float VoiceOverFloorRatio = 1.4125f; // +3 dB above ambient floor
    private const float FastRiseDbPerSec = 24f;
    private const float SlowRiseDbPerSec = 1.5f;
    private const float FastPeriodSeconds = 1.0f;

    private float? floor;
    private float startupCeiling;
    private float elapsedSeconds;

    public float Floor => floor ?? MinTrackedLevel;

    public void Reset()
    {
        floor = null;
        startupCeiling = 0f;
        elapsedSeconds = 0f;
    }

    public void Update(float rms, float durationSeconds)
    {
        if (rms <= MinTrackedLevel || durationSeconds <= 0f) return;
        elapsedSeconds += durationSeconds;
        if (floor is not { } current)
        {
            // The first non-silent block might already contain speech: start 12 dB conservative
            // and only allow fast startup convergence up to this initial ambient ceiling.
            startupCeiling = rms;
            floor = MathF.Max(MinTrackedLevel, rms * 0.25f);
            return;
        }
        if (rms < startupCeiling) startupCeiling = rms;

        var fastEligible = elapsedSeconds <= FastPeriodSeconds && current < startupCeiling;
        var riseDbPerSec = fastEligible ? FastRiseDbPerSec : SlowRiseDbPerSec;
        var maxRise = current * MathF.Pow(10f, riseDbPerSec * durationSeconds / 20f);
        if (fastEligible) maxRise = MathF.Min(maxRise, startupCeiling);
        floor = MathF.Max(MinTrackedLevel, MathF.Min(rms, maxRise));
    }

    public bool IsVoice(float rms, float minVoiceRms) =>
        rms > MathF.Max(minVoiceRms, Floor * VoiceOverFloorRatio);
}

/// Streaming loudness normalizer for 16 kHz mono microphone speech:
/// 80 Hz high-pass (removes DC/desk rumble) -> noise-floor-aware smooth AGC targeting -20 dBFS ->
/// -1 dBFS soft-knee peak limiter. Intentionally avoids neural denoising (RNNoise), which degrades
/// far-field ASR accuracy.
public sealed class SpeechLoudnessNormalizer
{
    public const int DefaultSampleRate = 16000;
    public const float TargetRms = 0.10f;            // -20 dBFS speech loudness target
    public const float PeakLimit = 0.89125f;         // -1 dBFS output ceiling
    public const float MinGain = 0.5f;               // -6 dB max attenuation
    public const float MaxGain = 15.8489f;           // +24 dB max far-field boost
    private const float SpeechMinRms = 0.0018f;      // ~-55 dBFS floor for speech estimation
    private const float MaxNoiseOutputRms = 0.022f;  // allow lifting weak speech in noisy rooms while staying below VAD trigger
    private const float SoftKneeStart = 0.78f;
    private const float HangoverSeconds = 1.5f;
    private const float SpeechEnvelopeTau = 0.35f;
    private const float AttackTau = 0.05f;
    private const float ReleaseTau = 0.30f;
    private const float IdleRelaxTau = 4.0f;

    private readonly int sampleRate;
    private readonly int frameSamples;
    private readonly NoiseFloorTracker noiseFloor = new();

    // 2nd-order Butterworth high-pass biquad at 80 Hz (Direct Form II Transposed).
    private readonly float hpB0, hpB1, hpB2, hpA1, hpA2;
    private float hpZ1, hpZ2;

    private float speechRms;
    private float desiredGain = 1f;
    private float currentGain = 1f;
    private float silenceSeconds;

    public float CurrentGain => currentGain;
    public float NoiseFloor => noiseFloor.Floor;

    public SpeechLoudnessNormalizer(int sampleRate = DefaultSampleRate)
    {
        this.sampleRate = sampleRate > 0 ? sampleRate : DefaultSampleRate;
        frameSamples = Math.Max(64, this.sampleRate / 50); // 20 ms analysis frames

        // Compute 80 Hz 2nd-order Butterworth high-pass filter coefficients.
        const double cutoffHz = 80.0;
        var w0 = 2.0 * Math.PI * cutoffHz / this.sampleRate;
        var cosW0 = Math.Cos(w0);
        var alpha = Math.Sin(w0) / Math.Sqrt(2.0);
        var a0 = 1.0 + alpha;
        hpB0 = (float)((1.0 + cosW0) / 2.0 / a0);
        hpB1 = (float)(-(1.0 + cosW0) / a0);
        hpB2 = (float)((1.0 + cosW0) / 2.0 / a0);
        hpA1 = (float)(-2.0 * cosW0 / a0);
        hpA2 = (float)((1.0 - alpha) / a0);
    }

    public void Reset()
    {
        noiseFloor.Reset();
        hpZ1 = hpZ2 = 0f;
        speechRms = 0f;
        desiredGain = 1f;
        currentGain = 1f;
        silenceSeconds = 0f;
    }

    /// Processes a chunk of 16 kHz mono samples without modifying the input array.
    public float[] Process(float[] samples)
    {
        if (samples.Length == 0) return samples;
        var output = new float[samples.Length];

        var offset = 0;
        while (offset < samples.Length)
        {
            var count = Math.Min(frameSamples, samples.Length - offset);
            var dt = count / (float)sampleRate;

            // 1. High-pass filter and compute frame RMS.
            double sumSq = 0;
            for (var i = 0; i < count; i++)
            {
                var x = samples[offset + i];
                var y = hpB0 * x + hpZ1;
                hpZ1 = hpB1 * x - hpA1 * y + hpZ2;
                hpZ2 = hpB2 * x - hpA2 * y;
                output[offset + i] = y;
                sumSq += y * y;
            }
            var rms = (float)Math.Sqrt(sumSq / count);

            // 2. Update noise floor and compute speech-gated target gain.
            noiseFloor.Update(rms, dt);
            var noiseCap = noiseFloor.Floor > NoiseFloorTracker.MinTrackedLevel
                ? Math.Clamp(MaxNoiseOutputRms / noiseFloor.Floor, 1f, MaxGain)
                : MaxGain;

            if (noiseFloor.IsVoice(rms, SpeechMinRms))
            {
                silenceSeconds = 0f;
                var envAlpha = 1f - MathF.Exp(-dt / SpeechEnvelopeTau);
                speechRms = speechRms <= 0f ? rms : speechRms + envAlpha * (rms - speechRms);
                var rawTarget = TargetRms / MathF.Max(speechRms, SpeechMinRms);
                desiredGain = Math.Clamp(rawTarget, MinGain, MathF.Min(MaxGain, noiseCap));
            }
            else
            {
                silenceSeconds += dt;
                if (silenceSeconds > HangoverSeconds)
                {
                    var relaxAlpha = 1f - MathF.Exp(-dt / IdleRelaxTau);
                    var restingGain = MathF.Min(desiredGain, MathF.Min(4f, noiseCap));
                    desiredGain += relaxAlpha * (MathF.Min(1f, restingGain) - desiredGain);
                }
                desiredGain = MathF.Min(desiredGain, noiseCap);
            }

            // 3. Smooth gain (fast attack on loud bursts, gentle release on boosts) and ramp across frame.
            var prevGain = currentGain;
            var tau = desiredGain < currentGain ? AttackTau : ReleaseTau;
            var gainAlpha = 1f - MathF.Exp(-dt / tau);
            currentGain = prevGain + gainAlpha * (desiredGain - prevGain);

            var invCount = count > 1 ? 1f / (count - 1) : 0f;
            for (var i = 0; i < count; i++)
            {
                var g = prevGain + (currentGain - prevGain) * (i * invCount);
                output[offset + i] = SoftLimit(output[offset + i] * g);
            }

            offset += count;
        }

        return output;
    }

    private static float SoftLimit(float sample)
    {
        var abs = MathF.Abs(sample);
        if (abs <= SoftKneeStart) return sample;
        var span = PeakLimit - SoftKneeStart;
        var compressed = SoftKneeStart + span * MathF.Tanh((abs - SoftKneeStart) / span);
        var limited = MathF.Min(compressed, PeakLimit);
        return sample >= 0f ? limited : -limited;
    }
}

/// Wraps a live audio source (typically `MicSource`) with `SpeechLoudnessNormalizer`.
public sealed class NormalizedAudioSource : IAudioSource
{
    private readonly IAudioSource inner;
    private readonly SpeechLoudnessNormalizer normalizer;
    private readonly object gate = new();
    private bool paused;

    public event Action<float[]>? Samples;
    public event Action<string>? Failed;
    public bool CanWait => inner.CanWait;

    public NormalizedAudioSource(IAudioSource inner, int sampleRate = SpeechLoudnessNormalizer.DefaultSampleRate)
    {
        // Apply the hardware lifetime boundary here: ListenEngine sees the
        // gain wrapper and cannot otherwise retire the underlying mic on pause.
        this.inner = DeviceBoundary.Wrap(inner);
        normalizer = new SpeechLoudnessNormalizer(sampleRate);
        this.inner.Samples += OnSamples;
        this.inner.Failed += OnFailed;
    }

    private void OnSamples(float[] chunk)
    {
        float[] processed;
        lock (gate)
        {
            if (paused) return;
            processed = normalizer.Process(chunk);
        }
        Samples?.Invoke(processed);
    }

    private void OnFailed(string message) => Failed?.Invoke(message);

    public void Start()
    {
        Reset();
        inner.Start();
    }

    public void Stop() => inner.Stop();

    public void BeforePause()
    {
        lock (gate) paused = true;
        inner.BeforePause();
    }

    public void AfterPause()
    {
        Reset();
        inner.AfterPause();
    }

    private void Reset()
    {
        lock (gate)
        {
            normalizer.Reset();
            paused = false;
        }
    }

    public void Dispose()
    {
        inner.Samples -= OnSamples;
        inner.Failed -= OnFailed;
        inner.Dispose();
    }
}
