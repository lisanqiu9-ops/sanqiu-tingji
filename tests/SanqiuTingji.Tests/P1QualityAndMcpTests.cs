using System.Text.Json.Nodes;
using NAudio.Wave;
using SanqiuTingji.Audio;
using SanqiuTingji.Speech;
using Xunit;

namespace SanqiuTingji.Tests;

public sealed class P1QualityAndMcpTests
{
    [Fact]
    public void MultiChannelMicArrayDownmixPreservesLevelWithSilentAndPhaseInvertedChannels()
    {
        const int frames = 480;
        const int channels = 4;

        // Case 1: ch0+ch1 carry voice, ch2+ch3 are dead zeros (common on 4-ch Realtek arrays).
        // Naive /4 average would lose 6 dB (0.25 peak); smart downmix keeps full 0.50 peak.
        var silentPair = new float[frames * channels];
        for (var f = 0; f < frames; f++)
        {
            var s = 0.5f * MathF.Sin(2f * MathF.PI * 440f * f / 48000f);
            silentPair[f * channels + 0] = s;
            silentPair[f * channels + 1] = s;
        }
        var mono1 = Resampler.DownmixMultiChannel(silentPair, frames, channels);
        Assert.InRange(mono1.Max(MathF.Abs), 0.48f, 0.51f);

        // Case 2: ch0 has voice, ch1 is phase-inverted (-voice), ch2+ch3 are quiet noise.
        // Naive average would cancel voice to 0; smart downmix rejects anti-phase ch1 and keeps ch0.
        var antiPhase = new float[frames * channels];
        for (var f = 0; f < frames; f++)
        {
            var s = 0.5f * MathF.Sin(2f * MathF.PI * 440f * f / 48000f);
            antiPhase[f * channels + 0] = s;
            antiPhase[f * channels + 1] = -s;
        }
        var mono2 = Resampler.DownmixMultiChannel(antiPhase, frames, channels);
        Assert.InRange(mono2.Max(MathF.Abs), 0.48f, 0.51f);

        // Verify ToMonoFloat routes 4-ch IEEE float through smart downmix.
        var rawBytes = new byte[silentPair.Length * 4];
        Buffer.BlockCopy(silentPair, 0, rawBytes, 0, rawBytes.Length);
        var fmt = WaveFormat.CreateIeeeFloatWaveFormat(48000, 4);
        var monoFromBytes = Resampler.ToMonoFloat(rawBytes, rawBytes.Length, fmt);
        Assert.InRange(monoFromBytes.Max(MathF.Abs), 0.48f, 0.51f);
    }

    [Fact]
    public void ChineseItnNormalizesPowerEngineeringUnitsAndProtectsIdiomsAndWeekdays()
    {
        // Repair SenseVoice over-normalized weekdays.
        Assert.Equal("周四前提交，星期三复审，礼拜五定稿。", ChineseItn.Normalize("周4前提交，星期3复审，礼拜5定稿。"));

        // Normalize percentages, decimals, versions, years, negatives, time, and power-grid scale-prefixed units.
        var input = "今天下午三点半评审二点零版本，十千伏馈线光伏渗透率百分之八十五点六，分布式储能三百二十兆瓦，总容量五万千瓦，投资两百五十万元，二零二六年十二月二十日前完成，误差负零点五。";
        var actual = ChineseItn.Normalize(input);
        Assert.Contains("下午3点半", actual);
        Assert.Contains("2.0版本", actual);
        Assert.Contains("10千伏", actual);
        Assert.Contains("85.6%", actual);
        Assert.Contains("320兆瓦", actual);
        Assert.Contains("5万千瓦", actual);
        Assert.Contains("250万元", actual);
        Assert.Contains("2026年12月20日", actual);
        Assert.Contains("-0.5", actual);

        // Idioms, approximators, and protected collocations remain untouched.
        const string idioms = "十分满意，大家一起核对一下重点和一点儿细节，星期一上午三五天内搞定，二氧化碳减排。";
        Assert.Equal(idioms, ChineseItn.Normalize(idioms));
    }

    [Fact]
    public void GlossaryLearningExtractsLexicalDiffsAccumulatesEvidenceAndAppliesProposals()
    {
        var temp = Path.Combine(Path.GetTempPath(), "sanqiu-p1-learn-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(temp);
            var glossary = new Glossary(Path.Combine(temp, "glossary.json"));
            var learning = new GlossaryLearning(
                Path.Combine(temp, "glossary-candidates.json"),
                Path.Combine(temp, "glossary-proposals.json"));

            // 1. Lexical correction extraction.
            var pairs = GlossaryLearning.ExtractCorrections("今天评审台区缘和预测方案。", "今天评审台区源荷预测方案。");
            Assert.Single(pairs);
            Assert.Equal(("缘和", "源荷"), pairs[0]);

            // Full rewrite (>38% changed) and punctuation-only edits are ignored.
            Assert.Empty(GlossaryLearning.ExtractCorrections("今天天气不错。", "明天下午开电网调度会。"));
            Assert.Empty(GlossaryLearning.ExtractCorrections("你好世界", "你好，世界！"));

            // 2. Auto-learned polish diffs require >=2 evidence counts before surfacing.
            learning.RecordDiff("今天评审台区缘和预测方案。", "今天评审台区源荷预测方案。", "polish");
            Assert.Empty(learning.PendingSuggestions(glossary));
            learning.RecordDiff("明天继续看台区缘和预测结果。", "明天继续看台区源荷预测结果。", "polish");
            var ready = learning.PendingSuggestions(glossary);
            Assert.Single(ready);
            Assert.Equal("源荷", ready[0].After);

            // 3. Accepting adds to glossary and clears from pending; dismissing suppresses permanently.
            Assert.True(learning.Accept(ready[0].Id, glossary));
            Assert.NotNull(glossary.FindByText("源荷"));
            Assert.Contains("缘和", glossary.FindByText("源荷")!.Misheard);
            Assert.Empty(learning.PendingSuggestions(glossary));

            learning.RecordExplicit("网管", "网关", "manual");
            var manual = learning.PendingSuggestions(glossary);
            Assert.Single(manual);
            Assert.True(learning.Dismiss(manual[0].Id));
            Assert.Empty(learning.PendingSuggestions(glossary));
            learning.RecordExplicit("网管", "网关", "manual");
            Assert.Empty(learning.PendingSuggestions(glossary));
        }
        finally
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, true);
        }
    }

    [Fact]
    public void McpServerHandlesSearchDetailGlossaryAndProposalOnlyWrites()
    {
        var temp = Path.Combine(Path.GetTempPath(), "sanqiu-p1-mcp-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(temp);
            var store = new SessionStore(Path.Combine(temp, "Sessions"));
            var session = new Session
            {
                Id = "20261215-100000",
                Title = "重卡超充负荷柔性调控评审",
                Renamed = true,
                StartedAt = DateTime.UtcNow.AddHours(-2),
                EndedAt = DateTime.UtcNow.AddHours(-1),
                Lines =
                [
                    new TranscriptLine { Id = "l1", T = 10, Speaker = "them", Voice = 0, Src = "先核对阳泉重卡超充站的柔控曲线。", RawSrc = "先核对阳泉重卡超充站的肉控曲线。" },
                    new TranscriptLine { Id = "l2", T = 25, Speaker = "me", Src = "好的，我把 10千伏并网参数补到纪要里。" },
                ],
                UserNotes = [new UserNote { Id = "n1", T = 20, Text = "确认峰谷电价切换门槛", CreatedAt = DateTime.UtcNow }],
                Notes = new MeetingNotes
                {
                    Summary = "确认重卡超充柔控策略与并网参数。",
                    Todos = [new NoteItem { Text = "补充10千伏参数表", Owner = "三秋", Due = "周四" }],
                },
            };
            store.Import(session);

            var glossary = new Glossary(Path.Combine(temp, "glossary.json"));
            glossary.Save(new GlossaryTerm { Text = "柔控", Misheard = ["肉控"], Group = "电力专业" });

            var mcp = new McpServer(temp);

            // 1. Initialize + notification + tools/list
            var initResp = JsonNode.Parse(mcp.HandleJsonLine("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}""")!)!;
            Assert.Equal(McpServer.ProtocolVersion, initResp["result"]!["protocolVersion"]!.GetValue<string>());
            Assert.Null(mcp.HandleJsonLine("""{"jsonrpc":"2.0","method":"notifications/initialized"}"""));

            var listResp = JsonNode.Parse(mcp.HandleJsonLine("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""")!)!;
            Assert.Equal(4, listResp["result"]!["tools"]!.AsArray().Count);

            // 2. search_meetings
            var searchResp = JsonNode.Parse(mcp.HandleJsonLine("""{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"search_meetings","arguments":{"query":"柔控"}}}""")!)!;
            Assert.False(searchResp["result"]!["isError"]!.GetValue<bool>());
            var searchPayload = JsonNode.Parse(searchResp["result"]!["content"]![0]!["text"]!.GetValue<string>())!;
            Assert.Equal(1, searchPayload["returned"]!.GetValue<int>());
            var foundId = searchPayload["meetings"]![0]!["id"]!.GetValue<string>();

            // 3. get_meeting_detail
            var detailReq = "{\"jsonrpc\":\"2.0\",\"id\":4,\"method\":\"tools/call\",\"params\":{\"name\":\"get_meeting_detail\",\"arguments\":{\"session_id\":\"" + foundId + "\"}}}";
            var detailResp = JsonNode.Parse(mcp.HandleJsonLine(detailReq)!)!;
            var detailPayload = JsonNode.Parse(detailResp["result"]!["content"]![0]!["text"]!.GetValue<string>())!;
            Assert.Equal("确认重卡超充柔控策略与并网参数。", detailPayload["notes"]!["summary"]!.GetValue<string>());
            Assert.Equal("确认峰谷电价切换门槛", detailPayload["userNotes"]![0]!["text"]!.GetValue<string>());
            Assert.Equal("先核对阳泉重卡超充站的肉控曲线。", detailPayload["transcript"]![0]!["rawText"]!.GetValue<string>());

            // 4. propose_glossary_updates writes proposal file WITHOUT mutating glossary.json directly
            var propResp = JsonNode.Parse(mcp.HandleJsonLine("""{"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"propose_glossary_updates","arguments":{"summary":"重卡充换电高频术语","items":[{"before":"超冲","after":"超充","group":"电力专业"}]}}}""")!)!;
            Assert.False(propResp["result"]!["isError"]!.GetValue<bool>());
            Assert.Null(new Glossary(Path.Combine(temp, "glossary.json")).FindByText("超充")); // untouched until user confirms!

            var learning = new GlossaryLearning(
                Path.Combine(temp, "glossary-candidates.json"),
                Path.Combine(temp, "glossary-proposals.json"));
            var pending = learning.PendingSuggestions(glossary);
            Assert.Single(pending);
            Assert.Equal("超充", pending[0].After);
            Assert.Equal("mcp", pending[0].Source);
        }
        finally
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, true);
        }
    }
}
