using SanqiuTingji.Speech;
using Xunit;

namespace SanqiuTingji.Tests;

public sealed class SpeechOptimizationTests
{
    [Fact]
    public void TrySplitAtSentenceBoundariesReusesSingleDecodeWithoutReRunning()
    {
        var heard = new Recognized(
            "我们先看台区预测。好的没问题。",
            "zh-CN",
            ["我们", "先看", "台区", "预测", "。", "好的", "没", "问题", "。"],
            [0.1f, 0.5f, 0.9f, 1.3f, 1.7f, 2.3f, 2.7f, 3.0f, 3.3f])
        { RecognizerTag = "<|zh|>" };

        // Boundary mid-point between "。" (1.7 s) and "好的" (2.3 s) is 2.0 s.
        var split = heard.TrySplitAtSentenceBoundaries([2.0]);
        Assert.NotNull(split);
        Assert.Equal(2, split!.Count);
        Assert.Equal("我们先看台区预测。", split[0].Text);
        Assert.Equal("好的没问题。", split[1].Text);
        Assert.True(split[1].Times![0] < 0.5f); // shifted relative to piece start

        // Mid-sentence cut (1.0 s) has no matching sentence boundary -> returns null so caller re-decodes.
        Assert.Null(heard.TrySplitAtSentenceBoundaries([1.0]));
    }

    [Fact]
    public void TurnFinderFastPathAvoidsSlidingWindowScanAndReusesVoiceprint()
    {
        const int rate = Recognizer.SampleRate;

        // Case 1: 4.2 s single-speaker clip matching a known voice -> 1 embed total (reusable by SpeakerTagger).
        var calls1 = 0;
        var singleShort = new float[(int)(4.2 * rate)];
        var finder1 = new TurnFinder(
            _ => { calls1++; return [1f, 0f]; },
            (v, sim, margin) => v[0] >= sim ? 0 : null);
        var res1 = finder1.Find(singleShort, []);
        Assert.Empty(res1.Cuts);
        Assert.Equal(1, calls1);
        Assert.Single(res1.PiecePrints);
        Assert.NotNull(res1.PiecePrints[0]);

        // Case 2: 8.0 s single-speaker clip with no known voices -> 3 anchor probes only (not 14+ sliding windows).
        var calls2 = 0;
        var singleLong = new float[8 * rate];
        var finder2 = new TurnFinder(
            _ => { calls2++; return [1f, 0f]; },
            (_, _, _) => null);
        var res2 = finder2.Find(singleLong, []);
        Assert.Empty(res2.Cuts);
        Assert.Equal(3, calls2);
        Assert.Single(res2.PiecePrints);
        Assert.NotNull(res2.PiecePrints[0]);

        // Case 3: 6.0 s unpunctuated two-speaker clip (turn at 3.0 s) -> anchor probes detect change and cut accurately.
        const int turn = 3 * rate;
        var mixed = Enumerable.Range(0, 6 * rate).Select(i => (float)i).ToArray();
        float[]? MixedEmbed(float[] w)
        {
            var start = (int)w[0];
            var b = Enumerable.Range(start, w.Length).Count(i => i >= turn) / (float)w.Length;
            var a = 1f - b;
            var norm = MathF.Sqrt(a * a + b * b);
            return [a / norm, b / norm];
        }
        int? MixedNearest(float[] v, float sim, float margin)
        {
            if (v[0] >= sim && v[0] - v[1] >= margin) return 0;
            if (v[1] >= sim && v[1] - v[0] >= margin) return 1;
            return null;
        }
        var finder3 = new TurnFinder(MixedEmbed, MixedNearest);
        var res3 = finder3.Find(mixed, []);
        Assert.Single(res3.Cuts);
        Assert.InRange(res3.Cuts[0], turn - rate, turn + rate);
    }

    [Fact]
    public void SpeakerTaggerReusesPrecomputedVoiceprintWithoutCallingModel()
    {
        var modelCalled = false;
        var tagger = new SpeakerTagger(() => { modelCalled = true; return null; });
        var clip = new float[Recognizer.SampleRate * 3];

        var v0 = tagger.Voice(clip, [1f, 0f]);
        var v1 = tagger.Voice(clip, [0.99f, 0.1f]);

        Assert.False(modelCalled);
        Assert.Equal(0, v0);
        Assert.Equal(0, v1);
    }

    [Fact]
    public void RecognizerNormalizeLanguageHandlesAliases()
    {
        Assert.Equal("zh", Recognizer.NormalizeLanguage("zh-CN"));
        Assert.Equal("zh", Recognizer.NormalizeLanguage("ZH"));
        Assert.Equal("en", Recognizer.NormalizeLanguage("en-US"));
        Assert.Equal("yue", Recognizer.NormalizeLanguage("yue"));
        Assert.Equal("auto", Recognizer.NormalizeLanguage(null));
        Assert.Equal("auto", Recognizer.NormalizeLanguage("unknown"));
    }

    [Fact]
    public async Task TranscriptPolishFixesErrorsWithContextGuardsAgainstRewritesAndRestoresOriginal()
    {
        var temp = Path.Combine(Path.GetTempPath(), "sanqiutingji-polish-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new SessionStore(temp);
            var s = store.Begin();
            s.Title = "台区源荷预测优化二版评审";
            s.Lines =
            [
                new TranscriptLine { Id = "l1", T = 5, End = 10, Speaker = "them", Src = "今天评审台区缘和预测的接口。" },
                new TranscriptLine { Id = "l2", T = 12, End = 18, Speaker = "them", Src = "大家对这个方案没有意见。" },
                new TranscriptLine { Id = "l3", T = 20, End = 28, Speaker = "them", Src = "下周五前把负荷柔性调空数据发给李工。" },
            ];
            store.AddUserNote(s.Id, "最终口径以台区源荷预测二版为准，负责人李工", 6);
            store.End();

            var glossary = new Glossary(Path.Combine(temp, "glossary.json"));
            glossary.Save(new GlossaryTerm { Text = "台区源荷预测", Misheard = ["台区缘和预测"] });
            glossary.Save(new GlossaryTerm { Text = "负荷柔性调控", Misheard = ["负荷柔性调空"] });

            var capturedPrompts = new List<string>();
            var res = await TranscriptPolish.PolishWithRunnerAsync(
                store,
                s.Id,
                (prompt, _) =>
                {
                    capturedPrompts.Add(prompt);
                    // Include: 2 valid fixes, 1 hallucinated id (L99), 1 runaway expansion on L2 (must be rejected).
                    return Task.FromResult("""
                        ```json
                        {
                          "edits": [
                            {"id": "L1", "text": "今天评审台区源荷预测的接口。"},
                            {"id": "L2", "text": "经过全体参会人员长达三十分钟的充分热烈讨论之后大家一致认为对这个方案完全没有任何反对意见并且鼓掌通过了决议。"},
                            {"id": "L3", "text": "下周五前把负荷柔性调控数据发给李工。"},
                            {"id": "L99", "text": "不存在的行"}
                          ]
                        }
                        ```
                        """);
                },
                glossary);

            Assert.True(res.Success);
            Assert.Equal(2, res.EditedCount);
            Assert.Single(capturedPrompts);
            Assert.Contains("台区源荷预测", capturedPrompts[0]);
            Assert.Contains("负责人李工", capturedPrompts[0]);

            var updated = store.Get(s.Id)!;
            Assert.Equal("今天评审台区源荷预测的接口。", updated.Lines[0].Src);
            Assert.Equal("今天评审台区缘和预测的接口。", updated.Lines[0].RawSrc);
            // L2 runaway expansion was safely blocked.
            Assert.Equal("大家对这个方案没有意见。", updated.Lines[1].Src);
            Assert.Null(updated.Lines[1].RawSrc);
            Assert.Equal("下周五前把负荷柔性调控数据发给李工。", updated.Lines[2].Src);
            Assert.Equal("下周五前把负荷柔性调空数据发给李工。", updated.Lines[2].RawSrc);
            Assert.Equal(2, TranscriptPolish.PolishedLineCount(updated));

            // A second polish pass must preserve the original pre-polish RawSrc.
            await TranscriptPolish.PolishWithRunnerAsync(
                store, s.Id,
                (_, _) => Task.FromResult("""{"edits":[{"id":"L1","text":"今天评审台区源荷预测接口。"}]}"""),
                glossary);
            Assert.Equal("今天评审台区缘和预测的接口。", store.Get(s.Id)!.Lines[0].RawSrc);

            // One-click restore reverts all edited lines cleanly.
            var restored = TranscriptPolish.RestoreOriginal(store, s.Id);
            Assert.Equal(2, restored);
            var reverted = store.Get(s.Id)!;
            Assert.Equal("今天评审台区缘和预测的接口。", reverted.Lines[0].Src);
            Assert.Null(reverted.Lines[0].RawSrc);
            Assert.Equal("下周五前把负荷柔性调空数据发给李工。", reverted.Lines[2].Src);
            Assert.Null(reverted.Lines[2].RawSrc);
            Assert.Equal(0, TranscriptPolish.PolishedLineCount(reverted));
        }
        finally
        {
            try { if (Directory.Exists(temp)) Directory.Delete(temp, true); } catch { }
        }
    }
}
