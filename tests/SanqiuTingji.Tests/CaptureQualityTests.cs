using NAudio.Wave;
using SanqiuTingji.Audio;

namespace SanqiuTingji.Tests;

public sealed class CaptureQualityTests
{
    private static float[] Tone(int rate, int frequency, int count) =>
        Enumerable.Range(0, count).Select(i => (float)(.3 * Math.Sin(2 * Math.PI * i * frequency / rate))).ToArray();

    private static double Rms(IEnumerable<float> samples) => Math.Sqrt(samples.Average(v => (double)v * v));

    [Theory]
    [InlineData(48000, 173)]
    [InlineData(44100, 173)]
    [InlineData(44100, 882)]
    [InlineData(44100, 1)]
    public void ResamplingClockKeepsExactSampleCountAcrossPackets(int rate, int chunk)
    {
        var input = Tone(rate, 3300, rate);
        var stream = new Resampler(rate);
        long samples = 0;
        int received = 0;
        foreach (var packet in input.Chunk(chunk))
        {
            samples += packet.Length;
            received += stream.Process(packet).Length;
            Assert.Equal((samples * 16000 + rate - 1) / rate, received);
            Assert.Empty(stream.Process([]));
        }
        Assert.Equal(16000, received);
    }

    [Fact]
    public void CommonFortyEightKhzInputKeepsExistingSpeechFilter()
    {
        var stream = new Resampler(48000);
        Assert.Equal([.125f, .5f], stream.Process([.125f, .25f, .5f, .75f, 1f]));
        Assert.Equal([.375f, .75f], stream.Process([.25f, .5f, .5f, .75f, 1f]));
    }

    [Fact]
    public void AlreadySixteenKilohertzIsBitExactAndAllocationFree()
    {
        var samples = Tone(16000, 1300, 1889);
        Assert.Same(samples, new Resampler(16000).Process(samples));
    }

    private static byte[] FourChannels(float[] first, float[] second, float[] third, float[] fourth)
    {
        var interleaved = new float[first.Length * 4];
        for (int i = 0; i < first.Length; i++)
        {
            interleaved[4 * i] = first[i];
            interleaved[4 * i + 1] = second[i];
            interleaved[4 * i + 2] = third[i];
            interleaved[4 * i + 3] = fourth[i];
        }
        var bytes = new byte[interleaved.Length * sizeof(float)];
        Buffer.BlockCopy(interleaved, 0, bytes, 0, bytes.Length);
        return bytes;
    }

    [Fact]
    public void DuplicatedDigitalChannelsRemainBitExact()
    {
        var fmt = WaveFormat.CreateIeeeFloatWaveFormat(48000, 4);
        var mixer = new MicrophoneArrayMixer(48000, 4);
        var rng = new Random(123);
        var silent = new float[960];
        foreach (var scale in new[] { .4f, .15f, .02f, .003f, .0001f, .00001f })
        {
            var voice = Enumerable.Range(0, 960).Select(_ => scale * (2 * rng.NextSingle() - 1)).ToArray();
            var packet = FourChannels(voice, voice, silent, silent);
            Assert.Equal(voice, Resampler.ToMonoFloat(packet, packet.Length, fmt, mixer));
        }
    }

    [Fact]
    public void TwoCoherentMicsRecoverImmediatelyAfterAnIsolatedNoise()
    {
        var fmt = WaveFormat.CreateIeeeFloatWaveFormat(48000, 4);
        var mixer = new MicrophoneArrayMixer(48000, 4);
        var voice = Tone(48000, 400, 960);
        var weak = voice.Select(x => .02f * x).ToArray();
        var noise = Tone(48000, 1500, 960);
        var hum = noise.Select(x => .002f * x).ToArray();
        var silent = new float[960];
        var burst = FourChannels(silent, silent, noise, silent);
        Resampler.ToMonoFloat(burst, burst.Length, fmt, mixer);
        var onset = FourChannels(weak, weak, hum, silent);
        var mono = Resampler.ToMonoFloat(onset, onset.Length, fmt, mixer);
        Assert.True(Rms(mono.Zip(weak, (a, b) => a - b)) < .00001);
    }

    [Fact]
    public void OneNoisyChannelDoesNotReplaceTwoMatchingVoices()
    {
        var fmt = WaveFormat.CreateIeeeFloatWaveFormat(48000, 4);
        var mixer = new MicrophoneArrayMixer(48000, 4);
        var voice = Tone(48000, 400, 960);
        var near = voice.Select(x => .9f * x).ToArray();
        var noise = Tone(48000, 1500, 960).Select(x => x * 2).ToArray();
        var input = FourChannels(voice, near, noise, new float[960]);
        var mono = Resampler.ToMonoFloat(input, input.Length, fmt, mixer);
        Assert.True(Rms(mono.Zip(voice, (a, b) => a - b)) < .025);
    }

    [Theory]
    [InlineData(8, 3)]
    [InlineData(16, 4)]
    [InlineData(24, 6)]
    [InlineData(32, 8)]
    public void PcmArraySelectionIsRestrictedToTheMicrophone(int bits, int channels)
    {
        var fmt = new WaveFormat(48000, bits, channels);
        var mixer = new MicrophoneArrayMixer(48000, channels);
        int width = bits / 8;
        var bytes = new byte[960 * fmt.BlockAlign];
        var voice = new float[960];
        var noise = new float[960];
        for (int f = 0; f < voice.Length; f++)
        {
            voice[f] = f % 2 == 0 ? .25f : -.25f;
            noise[f] = f % 4 < 2 ? .5f : -.5f;
            for (int c = 0; c < channels; c++)
            {
                float sample = c < 2 ? voice[f] : c == 2 ? noise[f] : 0;
                // Exact powers of two need only the high byte. PCM8 is unsigned.
                int value = (int)(128 * sample) + (bits == 8 ? 128 : 0);
                bytes[(f * channels + c + 1) * width - 1] = unchecked((byte)value);
            }
        }
        Assert.Equal(voice, Resampler.ToMonoFloat(bytes, bytes.Length, fmt, mixer));
        Assert.Equal(noise, Resampler.ToMonoFloat(bytes, bytes.Length, fmt));
    }

    [Fact]
    public void IgnoreOnePacketBurstButFollowASustainedChange()
    {
        var fmt = WaveFormat.CreateIeeeFloatWaveFormat(48000, 4);
        var mixer = new MicrophoneArrayMixer(48000, 4);
        var first = Tone(48000, 400, 960);
        var second = Tone(48000, 1050, 960).Select(v => 2 * v).ToArray();
        var empty = new float[960];
        float[] Push(float[] a, float[] b)
        {
            var data = FourChannels(a, b, empty, empty);
            return Resampler.ToMonoFloat(data, data.Length, fmt, mixer);
        }
        for (int i = 0; i < 4; i++) Push(first, empty);
        Assert.Equal(first, Push(first, second));
        for (int i = 0; i < 8; i++) Push(first, second);
        Assert.Equal(second, Push(first, second));
        Assert.Equal(first, Push(first, empty));
    }

    [Fact]
    public void SingleVoiceRisingAboveSteadyBackgroundDoesNotLoseItsOnset()
    {
        var fmt = WaveFormat.CreateIeeeFloatWaveFormat(48000, 4);
        var mixer = new MicrophoneArrayMixer(48000, 4);
        var background = Tone(48000, 1500, 960).Select(v => v * .02f).ToArray();
        var low = Tone(48000, 400, 960).Select(v => v * .005f).ToArray();
        var voice = low.Select(v => v * 6).ToArray();
        var silent = new float[960];
        var steady = FourChannels(low, background, silent, silent);
        var rising = FourChannels(voice, background, silent, silent);
        for (int i = 0; i < 18; i++) Resampler.ToMonoFloat(steady, steady.Length, fmt, mixer);
        // Still reject an isolated spike, but don't spend 100 ms on the stationary input.
        Assert.Equal(background, Resampler.ToMonoFloat(rising, rising.Length, fmt, mixer));
        Assert.Equal(voice, Resampler.ToMonoFloat(rising, rising.Length, fmt, mixer));
    }

    [Fact]
    public void ADisconnectedPreferredMicDoesNotBlockAQuietSpeaker()
    {
        var fmt = WaveFormat.CreateIeeeFloatWaveFormat(48000, 4);
        var mixer = new MicrophoneArrayMixer(48000, 4);
        var voice = Tone(48000, 300, 960);
        var quiet = voice.Select(x => .01f * x).ToArray();
        var silent = new float[960];
        var oldInput = FourChannels(voice, silent, silent, silent);
        var nextInput = FourChannels(silent, quiet, silent, silent);
        Resampler.ToMonoFloat(oldInput, oldInput.Length, fmt, mixer);
        Assert.Equal(quiet, Resampler.ToMonoFloat(nextInput, nextInput.Length, fmt, mixer));
    }

    [Fact]
    public void NoResidualSignalIfAllChannelsFallSilent()
    {
        var fmt = WaveFormat.CreateIeeeFloatWaveFormat(48000, 4);
        var mixer = new MicrophoneArrayMixer(48000, 4);
        var signal = Tone(48000, 400, 960);
        var data = FourChannels(signal, signal.Select(x => -x).ToArray(), new float[960], new float[960]);
        Assert.Equal(signal, Resampler.ToMonoFloat(data, data.Length, fmt, mixer));
        Array.Clear(data);
        Assert.All(Resampler.ToMonoFloat(data, data.Length, fmt, mixer), s => Assert.Equal(0, s));
    }
}
