using System.Text.Json;

namespace SanqiuTingji.Tests;

public sealed class NotesVersionsTests
{
    private static NoteVersionMeta CloudMeta(string tplId = "detailed", string tplName = "详细纪要（深度整理）", long? ms = 46000) =>
        new(NoteVersionSource.Cloud, "DeepSeek · deepseek-v4-pro", tplId, tplName, "Simplified Chinese", ms);

    private static MeetingNotes MakeNotes(string summary, string? templateId = "detailed", string? title = null, bool final = true) =>
        new()
        {
            Title = title,
            Summary = summary,
            TemplateId = templateId,
            Topics = [new NoteTopic { Start = 0, Title = "议题一", Summary = "概要", Points = ["要点甲"] }],
            Conclusions = [new NoteItem { Text = "结论甲" }],
            Todos = [new NoteItem { Text = "待办甲", Owner = "林工", Due = "12月10日" }],
            Terms = [new NoteTerm { Name = "反向倒送", Note = "示例说明" }],
            Covered = 2,
            UpdatedAt = DateTime.UtcNow,
            Final = final,
        };

    private static Session CreateSessionWithLines(SessionStore store, params string[] texts)
    {
        var s = store.Begin();
        s.Lines = texts.Select((t, i) => new TranscriptLine { Id = $"L{i + 1}", T = i * 5, Src = t }).ToList();
        store.End();
        return store.Get(s.Id)!;
    }

    [Fact]
    public void FirstVersionIsAdoptedAndSecondKeepsExistingActive()
    {
        using var tmp = Directory.CreateTempSubdirectory("nv-1a-").AsTempFolder();
        var store = new SessionStore(tmp.FullName);
        var s = CreateSessionWithLines(store, "讨论台区功率预测口径。", "确定用户级仅抽样光伏户。");

        var ok1 = store.TryCommitNotesVersion(s.Id, MakeNotes("第一版纪要", title: "标题一"), CloudMeta(), keepExistingActive: true, default, out var v1, out var adopted1);
        Assert.True(ok1);
        Assert.True(adopted1);
        Assert.NotNull(v1);
        Assert.Equal(1, v1!.Seq);
        Assert.Equal("第一版纪要", store.Get(s.Id)!.Notes!.Summary);
        Assert.True(File.Exists(store.NotesVersionsPath(s.Id)));

        var ok2 = store.TryCommitNotesVersion(
            s.Id,
            MakeNotes("第二版纪要", templateId: "brief", title: "标题二"),
            new NoteVersionMeta(NoteVersionSource.Cli, "Antigravity (agy)", "brief", "精简汇报", DurationMs: 31000),
            keepExistingActive: true,
            default,
            out var v2,
            out var adopted2);

        Assert.True(ok2);
        Assert.False(adopted2);
        Assert.NotNull(v2);
        Assert.Equal(2, v2!.Seq);
        // Active session.Notes stays on v1 both in memory and on disk.
        Assert.Equal("第一版纪要", store.Get(s.Id)!.Notes!.Summary);

        var reloaded = new SessionStore(tmp.FullName);
        Assert.Equal("第一版纪要", reloaded.Snapshot(s.Id)!.Notes!.Summary);
        var state = reloaded.GetNotesVersions(s.Id);
        Assert.False(state.IsImplicitLegacy);
        Assert.Equal(2, state.Versions.Count);
        Assert.Equal(v1.Id, state.ActiveVersionId);
        Assert.Equal("第二版纪要", state.Find(v2.Id)!.Notes.Summary);
        Assert.Equal("Antigravity (agy)", state.Find(v2.Id)!.EngineLabel);
        Assert.Equal("精简汇报", state.Find(v2.Id)!.TemplateName);
    }

    [Fact]
    public void LegacySessionLazyLoadsWithoutWritingAndMigratesOnSecondVersion()
    {
        using var tmp = Directory.CreateTempSubdirectory("nv-legacy-").AsTempFolder();
        var store = new SessionStore(tmp.FullName);
        var s = CreateSessionWithLines(store, "历史会议第一句。");
        s.Notes = MakeNotes("老版本已有好纪要", templateId: "weekly");
        store.SaveNow(s.Id);

        Assert.False(File.Exists(store.NotesVersionsPath(s.Id)));
        var initial = store.GetNotesVersions(s.Id);
        Assert.True(initial.IsImplicitLegacy);
        var only = Assert.Single(initial.Versions);
        Assert.Equal(1, only.Seq);
        Assert.Equal(NoteVersionSource.Legacy, only.SourceKind);
        Assert.Equal("老版本已有好纪要", only.Notes.Summary);
        // Reading must never write sidecar file.
        Assert.False(File.Exists(store.NotesVersionsPath(s.Id)));

        var ok = store.TryCommitNotesVersion(s.Id, MakeNotes("新版纪要"), CloudMeta(), keepExistingActive: true, default, out var v2, out var adopted);
        Assert.True(ok);
        Assert.False(adopted);
        Assert.Equal(2, v2!.Seq);
        Assert.True(File.Exists(store.NotesVersionsPath(s.Id)));

        var state = new SessionStore(tmp.FullName).GetNotesVersions(s.Id);
        Assert.Equal(2, state.Versions.Count);
        Assert.Equal("老版本已有好纪要", state.Versions[0].Notes.Summary);
        Assert.Equal(state.Versions[0].Id, state.ActiveVersionId);
        Assert.Equal("新版纪要", state.Versions[1].Notes.Summary);
        Assert.Equal("老版本已有好纪要", store.Get(s.Id)!.Notes!.Summary);
    }

    [Fact]
    public void AdoptUpdatesSessionAndSyncsTemplateAndRollsBackOnSessionWriteFailure()
    {
        using var tmp = Directory.CreateTempSubdirectory("nv-adopt-").AsTempFolder();
        var store = new SessionStore(tmp.FullName);
        var s = CreateSessionWithLines(store, "讨论排期。");

        store.TryCommitNotesVersion(s.Id, MakeNotes("V1", "detailed"), CloudMeta("detailed", "详细纪要"), true, default, out var v1, out _);
        store.TryCommitNotesVersion(s.Id, MakeNotes("V2", "weekly"), CloudMeta("weekly", "标准周会"), true, default, out var v2, out _);

        // Block session.json atomic swap -> adopt must fail and roll back ActiveVersionId to v1.
        var blocker = Path.Combine(store.Folder(s.Id), "session.json.notes.tmp");
        Directory.CreateDirectory(blocker);
        Assert.False(store.TryAdoptNotesVersion(s.Id, v2!.Id, syncTemplate: true, knownTemplates: NoteTemplates.BuiltIn));
        Assert.Equal(v1!.Id, new SessionStore(tmp.FullName).GetNotesVersions(s.Id).ActiveVersionId);
        Assert.Equal("V1", store.Get(s.Id)!.Notes!.Summary);
        Directory.Delete(blocker);

        // Unblocked -> adopt succeeds and syncs templateId.
        var ok = store.TryAdoptNotesVersion(s.Id, v2.Id, syncTemplate: true, knownTemplates: NoteTemplates.BuiltIn, defaultTemplateId: "detailed");
        Assert.True(ok);
        var diskStore = new SessionStore(tmp.FullName);
        var diskSession = diskStore.Snapshot(s.Id)!;
        Assert.Equal("V2", diskSession.Notes!.Summary);
        Assert.Equal("weekly", diskSession.TemplateId);
        Assert.Equal(v2.Id, diskStore.GetNotesVersions(s.Id).ActiveVersionId);
    }

    [Fact]
    public void DeleteBlocksActiveAndPreservesMonotonicSequenceNumbers()
    {
        using var tmp = Directory.CreateTempSubdirectory("nv-del-").AsTempFolder();
        var store = new SessionStore(tmp.FullName);
        var s = CreateSessionWithLines(store, "测试删除。");

        store.TryCommitNotesVersion(s.Id, MakeNotes("V1"), CloudMeta(), true, default, out var v1, out _);
        store.TryCommitNotesVersion(s.Id, MakeNotes("V2"), CloudMeta(), true, default, out var v2, out _);

        Assert.False(store.TryDeleteNotesVersion(s.Id, v1!.Id, out var err));
        Assert.False(string.IsNullOrEmpty(err));

        Assert.True(store.TryDeleteNotesVersion(s.Id, v2!.Id, out err));
        Assert.Null(err);

        store.TryCommitNotesVersion(s.Id, MakeNotes("V3"), CloudMeta(), true, default, out var v3, out _);
        Assert.Equal(3, v3!.Seq);

        var reloaded = new SessionStore(tmp.FullName).GetNotesVersions(s.Id);
        Assert.Equal([1, 3], reloaded.Versions.Select(v => v.Seq).ToArray());
    }

    [Fact]
    public void RenameWorksForArchivedAndImplicitLegacyVersions()
    {
        using var tmp = Directory.CreateTempSubdirectory("nv-rename-").AsTempFolder();
        var store = new SessionStore(tmp.FullName);
        var s = CreateSessionWithLines(store, "测试重命名。");
        s.Notes = MakeNotes("老稿");
        store.SaveNow(s.Id);

        var legacyId = store.GetNotesVersions(s.Id).ActiveVersionId!;
        Assert.True(store.TryRenameNotesVersion(s.Id, legacyId, "  发领导精简版  "));
        var state = new SessionStore(tmp.FullName).GetNotesVersions(s.Id);
        Assert.Equal("发领导精简版", state.Active!.Label);
        Assert.Equal("v1 · 发领导精简版", state.Active.DisplayTitle());

        Assert.True(store.TryRenameNotesVersion(s.Id, state.Active.Id, "   "));
        var cleared = new SessionStore(tmp.FullName).GetNotesVersions(s.Id);
        Assert.Null(cleared.Active!.Label);
    }

    [Fact]
    public void SyncActiveNotesVersionUpdatesOnlyAdoptedSnapshot()
    {
        using var tmp = Directory.CreateTempSubdirectory("nv-sync-").AsTempFolder();
        var store = new SessionStore(tmp.FullName);
        var s = CreateSessionWithLines(store, "讨论误识别词。");

        store.TryCommitNotesVersion(s.Id, MakeNotes("包含旧词的 v1"), CloudMeta(), true, default, out var v1, out _);
        store.TryCommitNotesVersion(s.Id, MakeNotes("包含旧词的 v2"), CloudMeta(), true, default, out var v2, out _);

        store.Mutate(s.Id, sess => sess.Notes!.Summary = "包含新词的 v1");
        store.SyncActiveNotesVersion(s.Id);

        var reloaded = new SessionStore(tmp.FullName).GetNotesVersions(s.Id);
        Assert.Equal("包含新词的 v1", reloaded.Find(v1!.Id)!.Notes.Summary);
        Assert.Equal("包含旧词的 v2", reloaded.Find(v2!.Id)!.Notes.Summary);
    }

    [Fact]
    public void ExternalSessionNotesEditIsPreservedAsSnapshot()
    {
        using var tmp = Directory.CreateTempSubdirectory("nv-ext-").AsTempFolder();
        var store = new SessionStore(tmp.FullName);
        var s = CreateSessionWithLines(store, "测试外部编辑。");
        store.TryCommitNotesVersion(s.Id, MakeNotes("原始 V1"), CloudMeta(), true, default, out _, out _);

        // Simulate older app editing session.json directly without updating notes-versions.json.
        var sessionFile = Path.Combine(store.Folder(s.Id), "session.json");
        var disk = JsonSerializer.Deserialize<Session>(File.ReadAllText(sessionFile), Json.Options)!;
        disk.Notes = MakeNotes("旧版软件写入的纪要");
        File.WriteAllText(sessionFile, JsonSerializer.Serialize(disk, Json.Options));

        var store2 = new SessionStore(tmp.FullName);
        var view = store2.GetNotesVersions(s.Id);
        Assert.Equal(2, view.Versions.Count);
        Assert.Equal("旧版软件写入的纪要", view.Active!.Notes.Summary);

        store2.TryCommitNotesVersion(s.Id, MakeNotes("新生成 V3"), CloudMeta(), true, default, out var v3, out var adopted);
        Assert.False(adopted);
        Assert.Equal(3, v3!.Seq);
        Assert.Equal("旧版软件写入的纪要", store2.Get(s.Id)!.Notes!.Summary);
    }

    [Fact]
    public async Task WorkshopAndRunnerCommitVersionsWith1ASemantics()
    {
        using var tmp = Directory.CreateTempSubdirectory("nv-workshop-").AsTempFolder();
        var store = new SessionStore(tmp.FullName);
        var s = CreateSessionWithLines(store, "今天讨论配网预测一期方案。", "陈工负责核实数据接口。");
        var tpl = NoteTemplates.BuiltIn[0];

        var reply1 = """{"title":"一期方案","summary":"首版手工回填概要","topics":[{"t":0,"title":"方案","summary":"概述","points":["要点1"]}],"conclusions":["定下口径"],"todos":[{"text":"核实接口","owner":"陈工"}]}""";
        var r1 = NotesWorkshop.ImportReply(store, s.Id, reply1, tpl);
        Assert.True(r1.Success);
        Assert.True(r1.IsAdopted);
        Assert.Equal(1, r1.VersionSeq);

        var reply2 = """{"title":"二版方案","summary":"CLI 生成的二版概要","topics":[{"t":0,"title":"方案二","summary":"概述","points":["要点2"]}],"conclusions":["定下口径二"],"todos":[]}""";
        var r2 = await NotesWorkshop.GenerateWithRunnerAsync(store, s.Id, new StubRunner(reply2), tpl, engineLabel: "Antigravity (agy)");
        Assert.True(r2.Success);
        Assert.False(r2.IsAdopted);
        Assert.Equal(2, r2.VersionSeq);
        Assert.Equal("首版手工回填概要", store.Get(s.Id)!.Notes!.Summary);

        var state = store.GetNotesVersions(s.Id);
        Assert.Equal(2, state.Versions.Count);
        Assert.Equal(NoteVersionSource.Workshop, state.Versions[0].SourceKind);
        Assert.Equal(NoteVersionSource.Cli, state.Versions[1].SourceKind);
        Assert.Equal("Antigravity (agy)", state.Versions[1].EngineLabel);
        Assert.Equal("CLI 生成的二版概要", state.Versions[1].Notes.Summary);
    }

    [Fact]
    public void TranscriptFingerprintDetectsEditsWithoutLeakingText()
    {
        using var tmp = Directory.CreateTempSubdirectory("nv-hash-").AsTempFolder();
        var store = new SessionStore(tmp.FullName);
        var secretLine = "UNIQUE_SENSITIVE_PHRASE_42";
        var s = CreateSessionWithLines(store, secretLine);

        store.TryCommitNotesVersion(s.Id, MakeNotes("V1"), CloudMeta(), true, default, out var v1, out _);
        Assert.DoesNotContain(secretLine, v1!.TranscriptHash);
        Assert.False(v1.IsTranscriptStale(SessionStore.ComputeTranscriptHash(s.Lines)));

        store.Mutate(s.Id, sess => sess.Lines[0].Src = "已修正的逐字稿内容");
        Assert.True(v1.IsTranscriptStale(SessionStore.ComputeTranscriptHash(store.Get(s.Id)!.Lines)));
    }

    [Fact]
    public void FormattingHelpersProduceConciseLabels()
    {
        var v = new NoteVersion
        {
            Seq = 2,
            SourceKind = NoteVersionSource.Cli,
            EngineLabel = "Antigravity (agy) · gemini",
            TemplateName = "详细纪要（深度整理）",
            DurationMs = 74000,
            Notes = MakeNotes("概要内容"),
        };
        Assert.Equal("详细纪要", v.ShortTemplateName());
        Assert.Equal("agy", v.ShortEngineLabel());
        Assert.Equal("v2 · 详细纪要", v.DisplayTitle());
        Assert.Equal("1m 14s", v.FormatDuration());
        Assert.True(v.ApproxWordCount() > 10);

        var cloud = new NoteVersion { SourceKind = NoteVersionSource.Cloud, EngineLabel = "DeepSeek · deepseek-v4-pro", DurationMs = 45600 };
        Assert.Equal("DeepSeek", cloud.ShortEngineLabel());
        Assert.Equal("46s", cloud.FormatDuration());

        var ws = new NoteVersion { SourceKind = NoteVersionSource.Workshop, EngineLabel = "手工工坊回填" };
        Assert.Equal("手工工坊", ws.ShortEngineLabel());
        Assert.Equal("手动回填", ws.FormatDuration());
    }

    private sealed class StubRunner(string reply) : INotesRunner
    {
        public Task<string> RunAsync(string prompt, CancellationToken ct = default) => Task.FromResult(reply);
    }
}
