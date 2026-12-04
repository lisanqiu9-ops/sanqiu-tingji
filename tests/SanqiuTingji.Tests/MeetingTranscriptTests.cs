using SanqiuTingji.Speech;

namespace SanqiuTingji.Tests;

public class MeetingTranscriptTests
{
    [Theory]
    [InlineData("API 预算：１２.５ 万元（+8%），预计 3:30 PM。", "<|zh|>")]
    [InlineData("−5.2°C / 15 μm；12 kΩ ± 1%，4㎏，10m²。", "en-US")]
    [InlineData("-0.25", null)]
    [InlineData("𠀀與繁體中文", "zh-Hant-TW")]
    [InlineData("呢個 OK。", "yue")]
    public void AcceptsCompleteChineseEnglishAndNumbers(string text, string? tag) =>
        Assert.True(MeetingTranscript.Allows(text, tag));

    [Theory]
    [InlineData("接口 v2 は明天上线", "zh-CN")]
    [InlineData("from 会社 to 東京", "<|ja|>")]
    [InlineData("API v2 완료", "en")]
    [InlineData("API ｶﾅ 123", null)]
    [InlineData("议题 русский 42", null)]
    [InlineData("API مرحبا 42", "en")]
    [InlineData("API français", "en")]
    [InlineData("a\u0301", "en")]
    [InlineData("OK / 42", "fr-FR")]
    [InlineData("OK / 42", "<|nospeech|>")]
    [InlineData("……", "zh")]
    public void NeverQuotesTheRemainderOfARejectedUtterance(string text, string? tag) =>
        Assert.False(MeetingTranscript.Allows(text, tag));

    [Fact]
    public void NeitherGlossaryNorGuessedTagCanConcealTheOriginal()
    {
        Assert.False(MeetingTranscript.Allows(new Recognized("API Ready", "en") { OriginalText = "API 준비" }));
        Assert.False(MeetingTranscript.Allows(new Recognized("Ready", "en") { RecognizerTag = "<|fr|>" }));
        Assert.False(MeetingTranscript.Allows(new Recognized("API 준비", "en") { OriginalText = "API Ready" }));
    }

    [Fact]
    public void NonMeetingRecognitionAndTranslationStillSupportOtherLanguages()
    {
        Assert.Equal("ja", Languages.FromRecognizer("<|ja|>", "東京"));
        Assert.Contains(Languages.Target, language => language.Code == "fr");
        Assert.Equal("ja", Languages.FollowSystemTarget("en", ["ja-JP"]));
    }
}
