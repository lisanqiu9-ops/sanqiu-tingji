using SanqiuTingji.Speech;

namespace SanqiuTingji.Tests;

public class QuietSpeechTests
{
    private const int Rate = Recognizer.SampleRate;
    private const int Frame = Rate / 50;

    private static void Put(float[] ring, long start, int frames)
    {
        for (int i = 0; i < frames * Frame; i++)
            ring[(start + i) % ring.Length] = (i / Frame % 8) < 4 ? .003f : .012f;
    }

    [Fact]
    public void GapMayWrapButNeverIncludesEarlierCommittedAudioOrTheNextUtterance()
    {
        var ring = new float[5 * Rate];
        long start = ring.Length - Rate / 2;
        Put(ring, start, 80);
        long cursor = start + Frame;
        var found = QuietSpeech.Find(ring, ref cursor, start + 73 * Frame, flush: true);
        Assert.NotNull(found);
        Assert.Equal(start + Frame, found.Value.Start);
        Assert.Equal(start + 73 * Frame, found.Value.End);
        Assert.Null(QuietSpeech.Find(ring, ref cursor, start + 73 * Frame, flush: true));
    }

    [Fact]
    public void WaitsForAPauseAcrossPollsAndOffersEachIslandOnlyOnce()
    {
        var ring = new float[6 * Rate];
        Put(ring, Rate / 2, 80);
        Put(ring, 3 * Rate, 70);
        long cursor = 0;
        Assert.Null(QuietSpeech.Find(ring, ref cursor, 2 * Rate, flush: false));
        var one = QuietSpeech.Find(ring, ref cursor, 3 * Rate, flush: false);
        Assert.NotNull(one);
        var two = QuietSpeech.Find(ring, ref cursor, 5 * Rate, flush: false);
        Assert.NotNull(two);
        Assert.True(one.Value.End < two.Value.Start);
        Assert.Null(QuietSpeech.Find(ring, ref cursor, ring.Length, flush: true));
    }

    [Fact]
    public void RejectsConstantFanTapsAndLongContinuousNoise()
    {
        var ring = new float[12 * Rate];
        Array.Fill(ring, .01f, 0, 2 * Rate);
        ring[3 * Rate] = .9f;
        Put(ring, 4 * Rate, 351);
        long cursor = 0;
        Assert.Null(QuietSpeech.Find(ring, ref cursor, ring.Length, flush: true));
    }

    [Fact]
    public void OldSideOfAPauseCannotBeRecoveredOnResume()
    {
        var ring = new float[5 * Rate];
        Put(ring, 0, 75);
        long cursor = 2 * Rate;
        Assert.Null(QuietSpeech.Find(ring, ref cursor, ring.Length, flush: true));
    }

    private static Recognized Heard(string text) =>
        new(text, "zh-CN", Times: [0.12f, .42f, .78f, 1.20f, 1.56f, 1.86f]);

    [Fact]
    public void RequiresSustainedWordsWithRealTimeCoverage()
    {
        Assert.True(QuietSpeech.Plausible(Heard("我稍后再过来。"), 2 * Rate));
        Assert.False(QuietSpeech.Plausible(Heard("嗯"), 2 * Rate));
        Assert.False(QuietSpeech.Plausible(Heard("嗯嗯嗯嗯嗯嗯"), 2 * Rate));
        Assert.False(QuietSpeech.Plausible(Heard("我稍后再过来。") with { Times = null }, 2 * Rate));
        Assert.False(QuietSpeech.Plausible(Heard("我稍后再过来。") with { Times = [.1f, float.NaN, 1, 1.8f] }, 2 * Rate));
        Assert.False(QuietSpeech.Plausible(Heard("我稍后再过来。") with { Times = [.1f, .6f, .5f, 1.8f] }, 2 * Rate));
        Assert.False(QuietSpeech.Plausible(Heard("我稍后再过来。"), 5 * Rate));
        Assert.False(QuietSpeech.Plausible(Heard("我稍后再过来。") with { Lang = "ja" }, 2 * Rate));
    }

    [Fact]
    public void RejectsASequenceOfShortMatchesAndAnUnstableEnding()
    {
        var heard = Heard("我们明天上午一起开会讨论");
        Assert.False(QuietSpeech.Agrees(heard, Heard("我们今天上午一块开会商量")));
        Assert.False(QuietSpeech.Agrees(heard, Heard("我们明天上午一起下楼吃饭")));
        Assert.True(QuietSpeech.Agrees(heard, Heard("我们明天上午一起开个会讨论")));
        Assert.False(QuietSpeech.Agrees(heard, Heard("开会讨论")));
    }

    [Fact]
    public void WaitsForTrailingSpeechUnlessTheMeetingIsEnding()
    {
        var ring = new float[4 * Rate];
        Put(ring, 2 * Rate, 100);
        long cursor = 0;
        Assert.Null(QuietSpeech.Find(ring, ref cursor, ring.Length, flush: false));
        var tail = QuietSpeech.Find(ring, ref cursor, ring.Length, flush: true);
        Assert.NotNull(tail);
        Assert.Equal(2 * Rate - 8 * Frame, tail.Value.Start);
        Assert.Equal(ring.Length, tail.Value.End);
        Assert.Null(QuietSpeech.Find(ring, ref cursor, ring.Length, flush: true));
    }

    [Fact]
    public void ARejectedSoundDoesNotHideLaterSpeechOrLeakIntoItsPadding()
    {
        var ring = new float[5 * Rate];
        Array.Fill(ring, .03f, 0, 2 * Rate);
        Put(ring, 2 * Rate + 21 * Frame, 68);
        long cursor = 0;
        var gap = QuietSpeech.Find(ring, ref cursor, ring.Length, flush: true);
        Assert.NotNull(gap);
        Assert.InRange(gap.Value.Start, 2 * Rate, 2 * Rate + 21 * Frame);
        Assert.True(gap.Value.End < ring.Length);
        Assert.Null(QuietSpeech.Find(ring, ref cursor, ring.Length, flush: true));
    }

    [Fact]
    public void MatchingRawWordsMaySurviveDifferentGlossaryReplacements()
    {
        var a = Heard("现在就可以开始了") with { OriginalText = "现在就能开始了" };
        var b = Heard("现在可以开始了") with { OriginalText = "现在，就能开始了。" };
        Assert.True(QuietSpeech.Agrees(a, b));
        Assert.False(QuietSpeech.Agrees(a, b with { OriginalText = "现在かな开始了" }));
    }

    [Fact]
    public void MatchingGlossaryOutputCannotConfirmUnrelatedDecodes()
    {
        var a = Heard("明天早上再来开会。");
        Assert.True(QuietSpeech.Agrees(a, Heard("明天早上，再来开会！")));
        Assert.True(QuietSpeech.Agrees(a, Heard("天早上再来开会")));
        Assert.False(QuietSpeech.Agrees(a, Heard("明天早上可以休息")));
        Assert.False(QuietSpeech.Agrees(a, a with { OriginalText = "下午到车站去接人" }));
        Assert.False(QuietSpeech.Agrees(a, a with { RecognizerTag = "<|ja|>" }));
    }
}
