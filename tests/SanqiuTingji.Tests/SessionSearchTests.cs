namespace SanqiuTingji.Tests;

public class SessionSearchTests
{
    [Theory]
    [InlineData("预算 2026", true)]
    [InlineData("预算 2025", false)]
    [InlineData("  单位MW ", true)]
    [InlineData("ärger", true)]
    [InlineData("X 预算", true)]
    [InlineData("测译", false)]
    public void PreservesOrdinalIgnoreCaseAndFieldBoundaries(string query, bool match)
    {
        var session = new Session { Lines = [new() { Src = "ÄRGER X 预算 2026 单位mw 测", Dst = "译文" }] };
        Assert.Equal(match, SessionSearch.Matches(session, query));
    }

    [Theory]
    [InlineData("utf-8")]
    [InlineData("utf-16")]
    [InlineData("utf-32")]
    public void SearchesLatestEditsAndRespectsScopeAndCancellation(string encoding)
    {
        using var tmp = Directory.CreateTempSubdirectory("search-").AsTempFolder();
        var dir = Directory.CreateDirectory(Path.Combine(tmp.FullName, "a"));
        var session = new Session { Id = "a", Lines = [new() { Id = "1", Src = "会议内容" }] };
        File.WriteAllText(Path.Combine(dir.FullName, "session.json"), System.Text.Json.JsonSerializer.Serialize(session, Json.Options), System.Text.Encoding.GetEncoding(encoding));
        var store = new SessionStore(tmp.FullName);
        var b = store.Begin();
        store.AddUserNote(b.Id, "会议内容");
        Assert.Equal("a", Assert.Single(store.Search(["a", "missing"], "会议内容", default)));
        store.Mutate("a", s => s.Lines[0].Src = "修改后的文字");
        Assert.Equal(b.Id, Assert.Single(store.Search(["a", b.Id], "会议内容", default)));
        Assert.Throws<OperationCanceledException>(() => store.Search(["a"], "修改", new CancellationToken(true)));
        store.Flush();
    }

    [Fact]
    public void LoadingManyMeetingsIsolatesBadFilesAndPreservesCustomTagsAndOrder()
    {
        using var tmp = Directory.CreateTempSubdirectory("search-bulk-").AsTempFolder();
        for (var i = 0; i < 24; i++)
        {
            var folder = Directory.CreateDirectory(Path.Combine(tmp.FullName, $"m{i}"));
            var session = new Session
            {
                Id = $"m{i}", StartedAt = DateTime.UnixEpoch.AddDays(i),
                Lines = [new() { Id = "a", Speaker = "custom", SrcLang = "fr-CA", DstLang = "de", Src = $"样本{i}" }],
            };
            File.WriteAllText(Path.Combine(folder.FullName, "session.json"), i == 10 ? "{" : System.Text.Json.JsonSerializer.Serialize(session, Json.Options));
        }
        var store = new SessionStore(tmp.FullName);
        Assert.Equal(Enumerable.Range(0, 24).Reverse().Where(i => i != 10).Select(i => $"m{i}"), store.All.Select(m => m.Id));
        Assert.All(store.All, s =>
        {
            var line = Assert.Single(s.Lines);
            Assert.Equal(("custom", "fr-CA", "de"), (line.Speaker, line.SrcLang, line.DstLang));
        });
        Assert.Equal("m19", Assert.Single(store.Search(store.All.Select(s => s.Id), "样本19", default)));
    }

    [Fact]
    public void SearchesNotesAndBothTranscriptLanguages()
    {
        var session = new Session
        {
            Title = "Weekly",
            Lines = [new() { Src = "Original words", Dst = "译文" }],
            Notes = new()
            {
                Summary = "会议概要",
                Topics = [new() { Title = "议题", Points = ["关键观点"], Fishbone = new() { Question = "原因", Branches = [new() { Detail = "分析详情" }] } }],
                Sections = [new() { Title = "自定义", Items = [new() { Text = "行动", Owner = "张三", Due = "星期五" }] }],
                Terms = [new() { Name = "术语", Note = "说明", Heard = ["误识别"] }]
            }
        };
        foreach (var query in new[] { "weekly", "ORIGINAL", "译文", "概要", "关键观点", "原因", "分析详情", "自定义", "行动", "张三", "星期五", "说明", "误识别" })
            Assert.True(SessionSearch.Matches(session, query), query);
        Assert.False(SessionSearch.Matches(session, "不存在"));
        Assert.True(SessionSearch.Matches(new Session(), "  "));
        Assert.False(SessionSearch.Matches(new Session(), "missing"));
    }
}
