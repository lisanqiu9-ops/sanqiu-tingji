using SanqiuTingji.Speech;

namespace SanqiuTingji.Tests;

public class SpeechBoundaryTests
{
    private const int Frame = Recognizer.SampleRate / 50;

    private static float[] History(long end, int back, int count)
    {
        var ring = new float[2 * Recognizer.SampleRate];
        Array.Fill(ring, .04f);
        for (long i = end - (back + count) * Frame; i < end - back * Frame; i++)
            ring[i % ring.Length] = .002f;
        return ring;
    }

    [Theory]
    [InlineData(40, 8)]
    [InlineData(32, 4)]
    [InlineData(12, 6)]
    public void PicksTheMiddleOfAShortPauseAcrossRingWrap(int back, int count)
    {
        long end = 13L * Recognizer.SampleRate + 13;
        var history = History(end, back, count);
        long cut = SpeechBoundary.AtPause(history, end);
        Assert.Equal(end - (back + count / 2) * Frame, cut);
        Assert.InRange(end - cut, 10L * Frame, 80L * Frame);
    }

    [Fact]
    public void KeepsTheHardLimitForSilenceSteadyNoiseAndShortDips()
    {
        long end = 13L * Recognizer.SampleRate;
        var ring = History(end, 0, 0);
        Assert.Equal(end, SpeechBoundary.AtPause(ring, end));
        Assert.Equal(end, SpeechBoundary.AtPause(History(end, 35, 3), end));
        Assert.Equal(end, SpeechBoundary.AtPause(History(end, 0, 10), end));
        Assert.Equal(end, SpeechBoundary.AtPause(History(end, 6, 12), end));
        Assert.Equal(end, SpeechBoundary.AtPause(History(end, 80, 5), end));
        Assert.Equal(end, SpeechBoundary.AtPause(new float[ring.Length], end));
        Assert.Equal(end, SpeechBoundary.AtPause(new float[10], end));
        Assert.Equal(3, SpeechBoundary.AtPause(ring, 3));
    }

    [Fact]
    public void AQuietLeftEdgeIsNotAnEstablishedPause()
    {
        long end = 13L * Recognizer.SampleRate;
        // Both gaps would win by duration alone; neither has a clear lead-in.
        Assert.Equal(end, SpeechBoundary.AtPause(History(end, 68, 16), end));
        Assert.Equal(end, SpeechBoundary.AtPause(History(end, 67, 12), end));
        var history = History(end, 68, 16);
        for (long i = end - 34 * Frame; i < end - 28 * Frame; i++)
            history[i % history.Length] = 0;
        Assert.Equal(end - 31 * Frame, SpeechBoundary.AtPause(history, end));
    }

    [Fact]
    public void IgnoresAFaintBackgroundSignalAndDoesNotModifyAudio()
    {
        long end = 20L * Recognizer.SampleRate + 7;
        float[] history = History(end, 26, 7);
        for (int i = 0; i < history.Length; i++) history[i] *= .04f;
        var before = history.ToArray();
        Assert.Equal(end, SpeechBoundary.AtPause(history, end));
        Assert.Equal(before, history);
    }
}
