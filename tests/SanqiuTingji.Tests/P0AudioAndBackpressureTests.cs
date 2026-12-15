using SanqiuTingji.Audio;
using SanqiuTingji.Speech;
using Xunit;

namespace SanqiuTingji.Tests;

public sealed class P0AudioAndBackpressureTests
{
    private const int Rate = 16000;

    [Fact]
    public void NoiseFloorTrackerTracksAmbientHumAndDetectsSpeechAboveFloor()
    {
        var tracker = new NoiseFloorTracker();
        // Feed 2.5 s of steady ambient noise at 0.005 RMS.
        for (var i = 0; i < 125; i++) tracker.Update(0.005f, 0.02f);

        Assert.InRange(tracker.Floor, 0.004f, 0.0055f);
        Assert.False(tracker.IsVoice(0.0055f, 0.001f)); // within +3 dB of room noise
        Assert.True(tracker.IsVoice(0.012f, 0.001f));   // clearly above +3 dB
    }

    [Fact]
    public void SpeechLoudnessNormalizerLiftsFarFieldSpeechWithoutBoostingQuietRoomNoise()
    {
        var norm = new SpeechLoudnessNormalizer(Rate);

        // 1. Feed 2.5 s of steady room noise (~-46 dBFS, amp ~0.007 => RMS ~0.005) — must stay well below VAD levels.
        var noisePeakOut = 0f;
        for (var f = 0; f < 125; f++)
        {
            var block = Sine(320, 250f, 0.007f, f * 320);
            var processed = norm.Process(block);
            if (f > 25) noisePeakOut = MathF.Max(noisePeakOut, Rms(processed));
        }
        Assert.True(noisePeakOut < 0.028f, $"Ambient noise was over-amplified to RMS {noisePeakOut:F4}");

        // 2. Now feed 1.5 s of quiet far-field speech (~-38 dBFS, RMS ~0.012) in a quiet room.
        var quietRoom = new SpeechLoudnessNormalizer(Rate);
        for (var f = 0; f < 50; f++) quietRoom.Process(Sine(320, 180f, 0.0005f, f * 320));
        float tailRms = 0;
        for (var f = 0; f < 75; f++)
        {
            var speech = Sine(320, 440f, 0.017f, f * 320); // RMS ~0.012 (-38.4 dBFS)
            var outp = quietRoom.Process(speech);
            if (f >= 50) tailRms = Rms(outp);
        }
        // Should be lifted significantly closer to -20 dBFS (0.10 RMS) from 0.012 RMS.
        Assert.InRange(tailRms, 0.06f, 0.14f);
    }

    [Fact]
    public void SpeechLoudnessNormalizerLimitsLoudBurstsAndRemovesDcOffsetWithoutMutatingInput()
    {
        var norm = new SpeechLoudnessNormalizer(Rate);
        var input = new float[Rate];
        for (var i = 0; i < input.Length; i++)
            input[i] = 0.25f + 0.95f * MathF.Sin(2f * MathF.PI * 500f * i / Rate);
        var snapshot = (float[])input.Clone();

        var output = norm.Process(input);

        // Input array is untouched.
        Assert.Equal(snapshot, input);
        // Peak strictly stays within -1 dBFS ceiling.
        var maxAbs = output.Max(MathF.Abs);
        Assert.True(maxAbs <= SpeechLoudnessNormalizer.PeakLimit + 1e-4f, $"Peak {maxAbs} exceeded limit");

        // Pure DC input converges toward zero thanks to 80 Hz high-pass filter.
        var dcNorm = new SpeechLoudnessNormalizer(Rate);
        var dc = Enumerable.Repeat(0.4f, Rate / 2).ToArray();
        var dcOut = dcNorm.Process(dc);
        var tailDcMean = dcOut[^1600..].Average();
        Assert.True(MathF.Abs(tailDcMean) < 0.01f, $"DC offset remained: {tailDcMean}");
    }

    [Fact]
    public void ListenEngineAdaptivePartialIntervalEnforcesCpuBackpressure()
    {
        var baseEvery = TimeSpan.FromMilliseconds(600);

        // Fast decode (50 ms -> 4x = 200 ms < 600 ms): keeps base 600 ms.
        Assert.Equal(baseEvery, ListenEngine.NextPartialInterval(baseEvery, TimeSpan.FromMilliseconds(50), false, false));

        // Both channels talking: doubles base to 1200 ms.
        Assert.Equal(TimeSpan.FromMilliseconds(1200), ListenEngine.NextPartialInterval(baseEvery, TimeSpan.FromMilliseconds(100), true, false));

        // Slow CPU decode (450 ms -> 4x = 1800 ms): backs off to keep preview CPU <= 25%.
        Assert.Equal(TimeSpan.FromMilliseconds(1800), ListenEngine.NextPartialInterval(baseEvery, TimeSpan.FromMilliseconds(450), false, false));

        // Severe stall (3000 ms -> 4x = 12 s): capped at 4 s so live subtitles still refresh.
        Assert.Equal(TimeSpan.FromSeconds(4), ListenEngine.NextPartialInterval(baseEvery, TimeSpan.FromSeconds(3), false, false));

        // Mic echo uses 5x base (3000 ms) unless adaptive is even larger.
        Assert.Equal(TimeSpan.FromMilliseconds(3000), ListenEngine.NextPartialInterval(baseEvery, TimeSpan.FromMilliseconds(100), false, true));
    }

    [Fact]
    public void LeadingSilencePadProtectsAbruptOnsetAndCompensatesTimestamps()
    {
        // Case 1: Abrupt speech right at sample 0 gets 120 ms zero pad.
        var abrupt = Sine(Rate / 2, 400f, 0.2f, 0);
        var (padded, padSec) = ListenEngine.PadLeadingSilenceIfNeeded(abrupt, Rate);
        Assert.Equal(0.12f, padSec, 3);
        Assert.Equal(abrupt.Length + 1920, padded.Length);
        Assert.All(padded[..1920], s => Assert.Equal(0f, s));
        Assert.Equal(abrupt[0], padded[1920]);

        // Shifting timestamps compensates for the 0.12 s pad and preserves SentenceEnds alignment.
        var recognized = new Recognized("好的。可以。", "zh-CN",
            ["好", "的", "。", "可", "以", "。"],
            [0.10f, 0.22f, 0.32f, 0.72f, 0.82f, 0.92f])
        { RecognizerTag = "<|zh|>" };
        var shifted = ListenEngine.ShiftTimestamps(recognized, padSec);
        Assert.Equal(0f, shifted.Times![0], 3);
        Assert.Equal(0.10f, shifted.Times[1], 3);
        Assert.Equal(0.20f, shifted.Times[2], 3);
        Assert.Equal(0.60f, shifted.Times[3], 3);
        Assert.Equal("<|zh|>", shifted.RecognizerTag);

        // Case 2: Clip that already begins with 100 ms of quiet returns untouched without allocation.
        var gentle = new float[Rate / 2];
        Array.Copy(Sine(Rate / 4, 400f, 0.2f, 0), 0, gentle, 1600, Rate / 4);
        var (same, zeroPad) = ListenEngine.PadLeadingSilenceIfNeeded(gentle, Rate);
        Assert.Equal(0f, zeroPad);
        Assert.Same(gentle, same);
    }

    [Fact]
    public void RecordingInputTracksPendingSamplesForBackpressure()
    {
        var input = new RecordingInput();
        input.Feed(new float[320], canWait: false);
        input.Feed(new float[640], canWait: false);
        Assert.Equal(960, input.PendingSamples);
        input.CompleteAdding();

        var seen = 0;
        foreach (var chunk in input.Read(CancellationToken.None))
        {
            seen++;
            if (seen == 1) Assert.Equal(640, input.PendingSamples);
        }
        Assert.Equal(0, input.PendingSamples);
    }

    [Fact]
    public void NormalizedAudioSourceForwardsNormalizedChunksAndResetsOnAfterPause()
    {
        var fake = new FakeSource();
        using var wrapped = new NormalizedAudioSource(fake, Rate);
        var received = new List<float[]>();
        wrapped.Samples += received.Add;

        wrapped.Start();
        // Feed quiet room then quiet speech so gain lifts above 1x.
        for (var i = 0; i < 40; i++) fake.Push(Sine(320, 180f, 0.0005f, i * 320));
        for (var i = 0; i < 60; i++) fake.Push(Sine(320, 440f, 0.017f, i * 320));
        var liftedRms = Rms(received[^1]);
        Assert.True(liftedRms > 0.05f, $"Expected lifted RMS > 0.05, got {liftedRms:F4}");

        // AfterPause resets normalizer state back to unity gain before the next stretch.
        wrapped.BeforePause();
        wrapped.AfterPause();
        fake.Push(Sine(320, 440f, 0.017f, 0));
        var resetRms = Rms(received[^1]);
        Assert.True(resetRms < liftedRms * 0.6f, $"Expected reset RMS well below {liftedRms:F4}, got {resetRms:F4}");
    }

    private sealed class FakeSource : IAudioSource
    {
        public event Action<float[]>? Samples;
        public event Action<string>? Failed { add { } remove { } }
        public void Push(float[] chunk) => Samples?.Invoke(chunk);
        public void Start() { }
        public void Stop() { }
        public void Dispose() { }
    }

    private static float[] Sine(int count, float freqHz, float amp, int sampleOffset)
    {
        var buf = new float[count];
        for (var i = 0; i < count; i++)
            buf[i] = amp * MathF.Sin(2f * MathF.PI * freqHz * (sampleOffset + i) / Rate);
        return buf;
    }

    private static float Rms(float[] samples)
    {
        double sum = 0;
        foreach (var s in samples) sum += s * s;
        return (float)Math.Sqrt(sum / Math.Max(1, samples.Length));
    }
}
