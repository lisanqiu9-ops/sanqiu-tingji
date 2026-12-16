using SanqiuTingji.Audio;
using SanqiuTingji.Speech;

namespace SanqiuTingji.Tests;

public class SpeechOnsetTests
{
    private const int Rate = 16000;

    [Fact]
    public void RestoresQuietAnswerAcrossRingWrapAndKeepsEndTime()
    {
        var history = new float[Rate * 3];
        long start = history.Length + 1600;
        Array.Fill(history, .008f, history.Length - 12000, 2400);
        var original = new float[6400];
        original[^1] = .1f;
        var audio = SpeechOnset.Restore(history, start + original.Length, 0, ref start, original);
        Assert.InRange(start, history.Length + 1600 - 19200, history.Length - 12000);
        Assert.Equal(.008f, audio[history.Length - 12000 - start]);
        Assert.Equal(.1f, audio[^1]);
        Assert.Equal(history.Length + 8000, start + audio.Length);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StationaryHumOrOneClickDoesNotTriggerLongLookback(bool click)
    {
        var history = new float[Rate * 3];
        Array.Fill(history, .003f);
        if (click) history[Rate] = .7f;
        long start = Rate * 2;
        SpeechOnset.Restore(history, start + 3200, 0, ref start, new float[3200]);
        Assert.InRange(start, Rate * 2 - 3200, Rate * 2);
    }

    [Fact]
    public void CannotReplayAnEarlierSentenceOrCrossAPause()
    {
        var history = new float[Rate * 3];
        Array.Fill(history, .09f, 18000, 13200);
        long start = 32000;
        var clip = SpeechOnset.Restore(history, 40000, 31200, ref start, new float[8000]);
        Assert.True(start >= 31200);
        Assert.DoesNotContain(.09f, clip);
        Assert.Equal(40000, start + clip.Length);
    }

    [Fact]
    public void ForcedCutAndOverwrittenHistoryNeverAddAudio()
    {
        var ring = new float[Rate * 3];
        long start = 32000;
        var original = new float[6400];
        Assert.Same(original, SpeechOnset.Restore(ring, 38400, start, ref start, original));
        Assert.Same(original, SpeechOnset.Restore(ring, 96000, 0, ref start, original));
        Assert.Equal(32000, start);
    }

    [Fact]
    public void OverloadCountersExcludePauseAndShutdown()
    {
        var input = new RecordingInput(1);
        input.Feed([1], false);
        input.Feed([2, 3], false);
        input.SetPaused(true);
        input.Feed([4], false);
        input.CompleteAdding();
        input.Feed([5], false);
        Assert.Equal(2, input.DroppedSamples);
        Assert.Equal(1, input.Samples);
    }
}
