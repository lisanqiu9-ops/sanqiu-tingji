using SanqiuTingji.Speech;

namespace SanqiuTingji.Tests;

public sealed class SpeakerTextTests
{
    private static Recognized Exchange() => new("明天开会好的知道了", "zh-CN",
        ["明", "天", "开", "会", "好", "的", "知", "道", "了"],
        [.1f, .5f, 1f, 1.5f, 2f, 2.4f, 3f, 3.4f, 3.8f]);

    // Three clear examples per voice teach the actual clusterer both speakers.
    // The last four seconds switch from the first voice to the second at 14 s.
    private static (MeetingRedo.Plan Plan, int Decodes) Review(Action<TranscriptLine>? change = null)
    {
        const int rate = Recognizer.SampleRate;
        var pcm = new float[16 * rate];
        var lines = new List<TranscriptLine>();
        for (var i = 0; i < 8; i++)
        {
            Array.Fill(pcm, i % 2 == 0 ? 1f : -1f, i * 2 * rate, 2 * rate);
            if (i < 6) lines.Add(new TranscriptLine
            {
                Id = i.ToString(), T = 2 * i, End = 2 * i + 2, Voice = i % 2, Src = "发言示例"
            });
        }
        var last = new TranscriptLine { Id = "last", T = 12, End = 16, Voice = 0, Src = Exchange().Text };
        change?.Invoke(last);
        lines.Add(last);
        int decodes = 0;
        var plan = MeetingRedo.Run(pcm, lines,
            samples => samples[0] != samples[^1] ? null : samples[0] > 0 ? [1f, 0f] : [0f, 1f],
            samples => { decodes++; return samples.Length == rate * 4 ? Exchange() : new Recognized("错误短句", "zh-CN"); });
        return (plan, decodes);
    }

    [Fact]
    public void ReviewSeparatesVoicesWithoutChangingUnpunctuatedSpeech()
    {
        var (plan, calls) = Review();
        var parts = plan.Lines["last"];
        Assert.Equal(2, parts.Count);
        Assert.Equal("明天开会", parts[0].Text);
        Assert.Equal("好的知道了", parts[1].Text);
        Assert.Equal(0, parts[0].Voice);
        Assert.Equal(1, parts[1].Voice);
        Assert.Equal(14, parts[0].End);
        Assert.Equal(parts[0].End, parts[1].Start);
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData("manual")]
    [InlineData("polish")]
    [InlineData("different")]
    public void ReviewNeverReplacesSavedWording(string kind)
    {
        var (plan, _) = Review(line =>
        {
            if (kind == "manual") line.ManuallyEdited = true;
            if (kind == "polish") line.RawSrc = "精校前";
            if (kind == "different") line.Src = "另有发言内容";
        });
        Assert.Equal(0, plan.Split);
    }

    [Fact]
    public void MixedCutsKeepPunctuationAndSentencePieceWords()
    {
        var r = new Recognized("请看。PowerGrid 已收到", "zh-CN",
            ["请", "看", "。", "▁Power", "Grid", "已", "收", "到"],
            [.1f, .3f, .7f, 1.3f, 1.6f, 2f, 2.3f, 2.5f]);
        var pieces = TurnText.Align(r, [16000, 32000]);
        Assert.Equal(new[] { "请看。", "PowerGrid", "已收到" }, pieces.Select(p => p?.Text));
        Assert.Equal(0, pieces[2]!.Times![0]);
    }

    [Fact]
    public void KeepPreviouslyCorrectedTermAndRebaseItsOffset()
    {
        var r = new Recognized("可以查负荷预测", "zh-CN",
            ["可", "以", "查", "复", "合"], [.2f, .6f, 1.2f, 1.5f, 1.7f],
            [new TermFix("复合", "负荷预测", 3)]) { OriginalText = "可以查复合" };
        var pieces = TurnText.Align(r, [19200]);
        Assert.Equal("可以", pieces[0]!.Text);
        Assert.Null(pieces[0]!.Fixes);
        Assert.Equal("查负荷预测", pieces[1]!.Text);
        Assert.Equal("查复合", pieces[1]!.OriginalText);
        Assert.Equal(1, Assert.Single(pieces[1]!.Fixes!).At);
    }

    [Fact]
    public void NumberFormattingDoesNotMoveTheNextSpeakersWords()
    {
        var r = new Recognized("110千伏可以", "zh-CN",
            ["一", "百", "一", "十", "千", "伏", "可", "以"],
            [.1f, .3f, .5f, .7f, .9f, 1.1f, 1.7f, 2f]) { BeforeItn = "一百一十千伏可以" };
        var pieces = TurnText.Align(r, [27200]);
        Assert.Equal("110千伏", pieces[0]!.Text);
        Assert.Equal("可以", pieces[1]!.Text);
    }

    [Fact]
    public void UncertainBoundaryDoesNotDiscardEarlierReliablePieces()
    {
        var r = new Recognized("同意使用PowerGrid", "zh-CN",
            ["同", "意", "使", "用", "▁Power", "Grid"], [.1f, .4f, 1f, 1.3f, 1.7f, 2.4f]);
        var pieces = TurnText.Align(r, [16000, 38400]);
        Assert.Equal("同意", pieces[0]!.Text);
        Assert.Null(pieces[1]);
        Assert.Null(pieces[2]);
    }

    [Fact]
    public void InvalidTimingOrMismatchedTextCannotAssignWordsToAnotherVoice()
    {
        var r = Exchange();
        foreach (var bad in new[] { r with { Times = null }, r with { Text = "错误对应" },
                 r with { Times = [0, .1f] }, r with { Times = [0, .2f, .1f, 1, 2, 3, 4, 5, 6] },
                 r with { Times = [0, .2f, float.NaN, 1, 2, 3, 4, 5, 6] } })
            Assert.All(TurnText.Align(bad, [32000]), Assert.Null);
    }

    [Fact]
    public void OnlyReDecodeTheUncoveredVoiceBeforeTheFirstWord()
    {
        var r = new Recognized("我再确认", "zh-CN", ["我","再","确","认"], [2.6f, 3f, 3.2f, 3.6f]);
        var parts = TurnText.Align(r, [32000]);
        Assert.Null(parts[0]);
        Assert.Equal(r.Text, parts[1]!.Text);
        Assert.Equal(.6f, parts[1]!.Times![0], 3);
    }

    [Fact]
    public void ConsecutiveCutsInTheSameGapDoNotDuplicateTheOnlyWord()
    {
        var r = new Recognized("确实可以", "zh-CN", ["确","实","可","以"], [.2f, .6f, 3.4f, 3.7f]);
        var parts = TurnText.Align(r, [16000, 48000]);
        Assert.Equal("确实", parts[0]!.Text);
        Assert.Null(parts[1]);
        Assert.Equal("可以", parts[2]!.Text);
    }

    [Fact]
    public void NeverSplitInsideDecimalOrReplacedTerm()
    {
        var amount = new Recognized("是12.5兆瓦", "zh-CN", ["是", "12", ".", "5", "兆瓦"],
            [.1f, .4f, .9f, 1f, 1.6f]);
        Assert.All(TurnText.Align(amount, [16000]), Assert.Null);
        var term = new Recognized("查负荷", "zh-CN", ["查", "复", "合"], [.1f, .5f, 1f],
            [new TermFix("复合", "负荷", 1)]) { OriginalText = "查复合" };
        Assert.All(TurnText.Align(term, [16000]), Assert.Null);
    }

    [Fact]
    public void ReviewCannotRemoveInternalSpacesOrBreakSavedGlossaryTerms()
    {
        Assert.Equal(0, Review(l => l.Src = "明天 开会好的知道了").Plan.Split);
        Assert.Equal(0, Review(l => l.Fixes = [new LineFix { From = "开会号", To = "开会好" }]).Plan.Split);
        Assert.Equal(1, Review(l => l.Src = "明天开会 好的知道了").Plan.Split);
    }
}
