using System.Net;
using System.Text.Json;

namespace SanqiuTingji.Tests;

[Collection("Notes batch integration")]
public sealed class NoteSourceTests : IDisposable
{
    private readonly string local = Paths.Local, roaming = Paths.Roaming;
    private readonly NotesTempFolder.Folder scratch = Directory.CreateTempSubdirectory("source-env-").AsTempFolder();

    public NoteSourceTests() => Paths.Local = Paths.Roaming = scratch.FullName;
    public void Dispose()
    {
        Paths.Local = local;
        Paths.Roaming = roaming;
        scratch.Dispose();
    }

    private const string Reply = """
        {"summary":"确认交付安排和验收口径。",
         "topics":[{"title":"验收","points":[{"text":"按期完成","evidence":["N2"]}]}],
         "conclusions":[{"text":"确认口径","evidence":["N1","N2","N3"]}],
         "todos":[{"text":"交付","evidence":["L1"]}]}
        """;

    // Simulate the copy/paste path, reading the public prompt rather than package internals.
    private static string StampedReply(string prompt)
    {
        const string prefix = "\"sourceToken\":\"";
        var start = prompt.LastIndexOf(prefix, StringComparison.Ordinal);
        Assert.True(start >= 0);
        var end = prompt.IndexOf('"', start + prefix.Length);
        return Reply.Insert(1, prompt[start..(end + 1)] + ",");
    }

    private static NotesImportResult ImportVerified(SessionStore store, Session s, NotesPromptPackage? package = null)
    {
        package ??= NotesWorkshop.BuildPackage(s);
        var reply = StampedReply(Assert.Single(package.Chunks).Prompt);
        Assert.True(package.MatchesReply(reply));
        return NotesWorkshop.ImportReply(store, s.Id, reply, package: package);
    }

    private static Session Start(SessionStore store)
    {
        var s = store.Begin();
        s.Lines = [new() { Id = "line", T = 11, Src = "PRIVATE_TRANSCRIPT", Fixes = [new() { From = "x", To = "y" }] }];
        // Deliberately not in chronological order.
        s.UserNotes = [new() { Id = "a", T = 80, Text = "PRIVATE_A" }, new() { Id = "b", T = 15, Text = "PRIVATE_B" }];
        return s;
    }

    private static void EditWhileGenerating(Session s)
    {
        s.Lines[0].Src = "改后的逐字稿";
        s.Lines[0].T = 91;
        s.Lines[0].Fixes![0].To = "z";
        s.Lines.Add(new() { Id = "new", T = 120, Src = "新增一行" });
        s.UserNotes!.RemoveAt(0);
        s.UserNotes.Add(new() { Id = "c", T = 2, Text = "新手记" });
    }

    private static void CheckOriginal(NoteVersion version, Session before, Session after)
    {
        var check = new NoteSourceCheck(after);
        Assert.Equal(NoteSourceStatus.Current, version.GetSourceStatus(before));
        Assert.Equal(NoteSourceStatus.Stale, version.GetSourceStatus(check));
        Assert.Equal(1, version.CoveredLines);
        Assert.Equal(1, version.Notes.Covered);
        Assert.Equal(2, version.UserNoteCount);
        Assert.Equal("a", version.ResolveUserNote(before, 1)!.Id);
        Assert.Null(version.ResolveUserNote(check, 1));
        Assert.Equal("b", version.ResolveUserNote(check, 2)!.Id);
        Assert.Null(version.ResolveUserNote(check, 0));
        Assert.Null(version.ResolveUserNote(check, 3));
        Assert.Equal(15d, version.Notes.Topics.Single().PointTime(0));
        Assert.Equal(11d, version.Notes.Todos.Single().T);
        Assert.Equal([1, 2], version.Notes.Conclusions.Single().UserNoteRefs);
    }

    [Fact]
    public void WorkshopUsesDetachedPackageEvenAfterInputAndCurrentMeetingChange()
    {
        using var tmp = Directory.CreateTempSubdirectory("source-workshop-").AsTempFolder();
        var store = new SessionStore(tmp.FullName);
        var s = Start(store);
        store.End();
        var before = store.SnapshotForGeneration(s.Id)!;
        var package = NotesWorkshop.BuildPackage(s);
        Assert.Contains("[N1 01:20] PRIVATE_A", package.Chunks.Single().Prompt);
        Assert.Contains("[N2 00:15] PRIVATE_B", package.Chunks.Single().Prompt);
        store.Mutate(s.Id, EditWhileGenerating);
        Assert.Equal("y", before.Lines[0].Fixes![0].To);
        var result = ImportVerified(store, s, package);
        Assert.True(result.Success, result.Message);
        store.Flush();
        var disk = new SessionStore(tmp.FullName);
        var current = disk.Snapshot(s.Id)!;
        CheckOriginal(disk.GetNotesVersions(s.Id).Active!, before, current);
        Assert.Equal("改后的逐字稿", current.Lines[0].Src);
        var sidecar = File.ReadAllText(store.NotesVersionsPath(s.Id));
        Assert.DoesNotContain("PRIVATE_", sidecar);
        var sessionJson = File.ReadAllText(Path.Combine(store.Folder(s.Id), "session.json"));
        Assert.DoesNotContain("sourceFingerprint", sessionJson);
        Assert.DoesNotContain("userNoteIds", sessionJson);
        Assert.DoesNotContain("isLiveDraft", sessionJson);
        var other = Start(store);
        Assert.False(NotesWorkshop.ImportReply(store, other.Id, Reply, package: package).Success);
        Assert.Null(disk.GetNotesVersions(s.Id).Active!.ResolveUserNote(other, 1));
    }

    [Fact]
    public void ReopenedWorkshopAcceptsOldAndMissingMarkersWithoutBindingTheNewNoteAtN1()
    {
        using var tmp = Directory.CreateTempSubdirectory("source-reopened-").AsTempFolder();
        var store = new SessionStore(tmp.FullName);
        var s = Start(store);
        store.End();
        var old = StampedReply(NotesWorkshop.BuildPackage(s).Chunks.Single().Prompt);
        Assert.True(store.DeleteUserNote(s.Id, "a"));
        var current = NotesWorkshop.BuildPackage(s);
        foreach (var raw in new[] { old, Reply })
        {
            Assert.False(current.MatchesReply(raw));
            var result = NotesWorkshop.ImportReply(store, s.Id, raw, package: current);
            Assert.True(result.Success, result.Message);
            var v = store.GetNotesVersions(s.Id).Find(result.VersionId)!;
            Assert.Equal(NoteSourceStatus.Unknown, v.GetSourceStatus(s));
            Assert.Null(v.ResolveUserNote(s, 1));
            Assert.Null(v.Notes.Conclusions.Single().T);
            Assert.Equal([1, 2, 3], v.Notes.Conclusions.Single().UserNoteRefs);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MergeRequiresEveryPartialMarkerInOrderAndTheFinalMarker(bool swap)
    {
        using var tmp = Directory.CreateTempSubdirectory("source-merge-").AsTempFolder();
        var store = new SessionStore(tmp.FullName);
        var s = Start(store);
        s.Lines[0].Src = new string('甲', 3900);
        s.Lines.Add(new() { Id = "second", T = 100, Src = new string('乙', 3900) });
        s.UserNotes![0].T = null;
        store.End();
        var pkg = NotesWorkshop.BuildPackage(s, maxChunkChars: 7000);
        Assert.True(pkg.IsChunked);
        var parts = pkg.Chunks.Select(c => StampedReply(c.Prompt)).ToArray();
        Assert.True(pkg.MatchesReply(parts[0], 1));
        Assert.False(pkg.MatchesReply(parts[0], 2));
        if (swap) Array.Reverse(parts);
        var merged = StampedReply(NotesWorkshop.BuildMergePrompt(s, parts, package: pkg));
        Assert.Equal(!swap, pkg.MatchesReply(merged));
        Assert.False(pkg.MatchesReply(parts[0]));
        var result = NotesWorkshop.ImportReply(store, s.Id, merged, package: pkg);
        Assert.True(result.Success, result.Message);
        var v = store.GetNotesVersions(s.Id).Active!;
        Assert.Equal(swap ? NoteSourceStatus.Unknown : NoteSourceStatus.Current, v.GetSourceStatus(s));
        Assert.Equal(swap ? null : "a", v.ResolveUserNote(s, 1)?.Id);
    }

    private sealed class Runner(Action<string> onPrompt) : INotesRunner
    {
        public Task<string> RunAsync(string prompt, CancellationToken ct = default)
        {
            onPrompt(prompt);
            return Task.FromResult(Reply);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CliUsesOriginalInputForSingleAndMergedReplies(bool chunked)
    {
        using var tmp = Directory.CreateTempSubdirectory("source-cli-").AsTempFolder();
        var store = new SessionStore(tmp.FullName);
        var s = Start(store);
        if (chunked)
        {
            s.Lines[0].Src = new string('甲', 3900);
            s.Lines.Add(new() { Id = "second", T = 100, Src = new string('乙', 3900) });
            s.UserNotes![0].T = null; // Only sent at merge time.
        }
        store.End();
        var before = store.SnapshotForGeneration(s.Id)!;
        var calls = 0;
        var runner = new Runner(prompt =>
        {
            if (++calls == 1) store.Mutate(s.Id, EditWhileGenerating);
            if (chunked && calls < 3) Assert.DoesNotContain("PRIVATE_A", prompt);
            else Assert.Contains("PRIVATE_A", prompt);
            Assert.DoesNotContain("新手记", prompt);
        });
        var result = await NotesWorkshop.GenerateWithRunnerAsync(store, s.Id, runner, maxChunkChars: chunked ? 7000 : 24000);
        Assert.True(result.Success, result.Message);
        store.Flush();
        var v = store.GetNotesVersions(s.Id).Active!;
        Assert.Equal(chunked ? 3 : 1, calls);
        Assert.Equal(NoteVersionSource.Cli, v.SourceKind);
        Assert.Equal(NoteSourceStatus.Current, v.GetSourceStatus(before));
        Assert.True(v.IsTranscriptStale(s));
        Assert.Equal(before.Lines.Count, v.CoveredLines);
        Assert.Equal("a", v.ResolveUserNote(before, 1)!.Id);
        Assert.Null(v.ResolveUserNote(s, 1));
        Assert.Equal("b", v.ResolveUserNote(s, 2)!.Id);
        Assert.Equal(15d, v.Notes.Topics.Single().PointTime(0));
        Assert.Equal(11d, v.Notes.Todos.Single().T);
    }

    private sealed class FakeChat : HttpMessageHandler
    {
        public Action? DuringRequest;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            DuringRequest?.Invoke();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new { choices = new[] {
                    new { message = new { content = Reply }, finish_reason = "stop" } } }))
            });
        }
    }

    [Fact]
    public async Task CloudFinalAfterEndReplacesOnlyTheRuntimeDraftAndKeepsOriginalBindings()
    {
        using var tmp = Directory.CreateTempSubdirectory("source-cloud-").AsTempFolder();
        var store = new SessionStore(tmp.FullName);
        var s = Start(store);
        var handler = new FakeChat();
        using var http = new HttpClient(handler);
        var provider = new AiProvider { Preset = "ollama", BaseUrl = "https://unused.invalid/v1", Model = "mock" };
        var ai = new AiClient(http) { Provider = () => provider };
        ai.Refresh();
        var engine = new NotesEngine(ai, store);
        var draft = await engine.Update(s.Id, false, default);
        Assert.True(draft.Success, draft.Message);
        store.End();
        var before = store.SnapshotForGeneration(s.Id)!;
        handler.DuringRequest = () => store.Mutate(s.Id, EditWhileGenerating);
        var result = await engine.Update(s.Id, true, default);
        Assert.True(result.Success, result.Message);
        Assert.True(result.IsAdopted);
        store.Flush();
        var version = Assert.Single(store.GetNotesVersions(s.Id).Versions);
        Assert.True(version.Notes.Final);
        CheckOriginal(version, before, s);
    }

    [Fact]
    public async Task CloudBatchCombinesBoundedPrefixAndTimedSlicesNotBudgetProbe()
    {
        var s = new Session
        {
            Id = "batch", StartedAt = DateTime.UtcNow,
            Lines = [new() { Id = "x", Src = new string('甲', 18000) }, new() { Id = "y", T = 400, Src = new string('乙', 18000) }],
            UserNotes = [new() { Id = "a", Text = new string('长', 30000) }, new() { Id = "b", Text = "不得补记" },
                new() { Id = "c", T = 400, Text = "末段证据" }]
        };
        var source = new NoteGenerationSource(s);
        var prompts = new System.Collections.Concurrent.ConcurrentBag<string>();
        var parsed = await NotesBatch.Generate(s.Lines, "Simplified Chinese", null, NoteTemplates.BuiltIn[0], s.StartedAt,
            prompt => { prompts.Add(prompt); return Task.FromResult(Reply); }, userNotes: s.UserNotes, source: source);
        Assert.Contains(prompts, p => p.Contains("[N1 补充] 长"));
        Assert.Contains(prompts, p => p.Contains("[N3 06:40] 末段证据"));
        Assert.DoesNotContain(prompts, p => p.Contains("不得补记"));
        Assert.Equal([1, 3], parsed.Conclusions.Single().UserNoteRefs);
        Assert.Equal(2, source.Count);
        Assert.Equal(new string?[] { "a", null, "c" }, source.Map());
    }

    [Fact]
    public void EmptyAndOverBudgetSlotsNeverShiftOrAcquireMappings()
    {
        using var tmp = Directory.CreateTempSubdirectory("source-cap-").AsTempFolder();
        var store = new SessionStore(tmp.FullName);
        var s = Start(store);
        s.UserNotes = [new() { Id = "blank", Text = " \r\n " }, new() { Id = "long", Text = new string('中', 1500) },
            new() { Id = "omitted", T = 3, Text = "未发送" }];
        store.End();
        var pkg = NotesWorkshop.BuildPackage(s, maxChunkChars: 2000);
        var prompt = Assert.Single(pkg.Chunks).Prompt;
        Assert.Contains("[N2 补充] 中", prompt);
        Assert.Contains('…', prompt);
        Assert.DoesNotContain("未发送", prompt);
        Assert.True(ImportVerified(store, s, pkg).Success);
        var v = store.GetNotesVersions(s.Id).Active!;
        Assert.Equal(1, v.UserNoteCount);
        Assert.Equal(1, v.Notes.UsedUserNotes);
        Assert.Equal([2], v.Notes.Conclusions.Single().UserNoteRefs);
        Assert.Null(v.ResolveUserNote(s, 1));
        Assert.Equal("long", v.ResolveUserNote(s, 2)!.Id);
        Assert.Null(v.ResolveUserNote(s, 3));
        Assert.Null(v.Notes.Conclusions.Single().T);
    }

    [Fact]
    public void RawPasteLegacyMigrationAndOldCommitHashesCannotGuessNoteIds()
    {
        using var tmp = Directory.CreateTempSubdirectory("source-old-").AsTempFolder();
        var store = new SessionStore(tmp.FullName);
        var s = Start(store);
        s.Notes = new MeetingNotes { Summary = "历史纪要", UsedUserNotes = 2, Conclusions = [new() { Text = "确认口径", T = 60, UserNoteRefs = [1] }] };
        store.End();
        Assert.True(store.GetNotesVersions(s.Id).IsImplicitLegacy);
        var pasted = NotesWorkshop.ImportReply(store, s.Id, Reply);
        Assert.True(pasted.Success);
        Assert.False(pasted.IsAdopted);
        Assert.Equal([1, 2, 3], pasted.Notes!.Conclusions.Single().UserNoteRefs);
        Assert.Null(pasted.Notes.Conclusions.Single().T);
        Assert.Null(pasted.Notes.UsedUserNotes);
        Assert.True(store.TryCommitNotesVersion(s.Id, pasted.Notes, new(NoteVersionSource.Cloud, "mock", null, null), true,
            default, out var old, out _));
        Assert.Equal(SessionStore.ComputeSourceHash(s.Lines, s.UserNotes), old!.TranscriptHash);
        var versions = new SessionStore(tmp.FullName).GetNotesVersions(s.Id).Versions;
        Assert.Equal(3, versions.Count);
        Assert.All(versions, v =>
        {
            Assert.Equal(NoteSourceStatus.Unknown, v.GetSourceStatus(s));
            Assert.Null(v.ResolveUserNote(s, 1));
        });
        s.UserNotes!.RemoveAt(0);
        Assert.True(old.IsTranscriptStale(s));
        Assert.Null(old.ResolveUserNote(s, 1));
    }

    [Fact]
    public void NoteOnlyMeetingTracksIdentityNotJustTextAndSurvivesDeletingEverything()
    {
        using var tmp = Directory.CreateTempSubdirectory("source-id-").AsTempFolder();
        var store = new SessionStore(tmp.FullName);
        var s = Start(store);
        s.Lines.Clear();
        store.End();
        var package = NotesWorkshop.BuildPackage(s);
        s.UserNotes![0].Id = "replacement";
        Assert.True(ImportVerified(store, s, package).Success);
        var v = store.GetNotesVersions(s.Id).Active!;
        Assert.Equal(SessionStore.ComputeSourceHash(s.Lines, s.UserNotes), v.TranscriptHash);
        Assert.True(v.IsTranscriptStale(s));
        Assert.Null(v.ResolveUserNote(s, 1));
        s.UserNotes[0].Id = "b";
        Assert.Null(v.ResolveUserNote(s, 2));
        s.UserNotes.Clear();
        Assert.True(v.IsTranscriptStale(s));
        Assert.True(v.IsTranscriptStale(""));
        Assert.Null(v.ResolveUserNote(s, 2));
    }

    [Fact]
    public void CloneAdoptionAndRollbackKeepPerVersionMapsButWholeReplacementClearsThem()
    {
        using var tmp = Directory.CreateTempSubdirectory("source-rollback-").AsTempFolder();
        var store = new SessionStore(tmp.FullName);
        var s = Start(store);
        store.End();
        Assert.True(ImportVerified(store, s).Success);
        var first = store.GetNotesVersions(s.Id).Active!;
        first.UserNoteIds![0] = "foreign";
        first.Notes.Conclusions[0].UserNoteRefs!.Clear();
        s.UserNotes!.Reverse();
        var second = ImportVerified(store, s);
        Assert.True(second.Success);
        Assert.True(store.TryRenameNotesVersion(s.Id, first.Id, "原版"));
        var blocker = Path.Combine(store.Folder(s.Id), "session.json.notes.tmp");
        Directory.CreateDirectory(blocker);
        var archived = File.ReadAllBytes(store.NotesVersionsPath(s.Id));
        Assert.False(store.TryAdoptNotesVersion(s.Id, second.VersionId!));
        Assert.Equal(archived, File.ReadAllBytes(store.NotesVersionsPath(s.Id)));
        Assert.Equal("a", store.GetNotesVersions(s.Id).Active!.ResolveUserNote(s, 1)!.Id);
        Directory.Delete(blocker);
        Assert.True(store.TryAdoptNotesVersion(s.Id, second.VersionId!));
        var reloaded = new SessionStore(tmp.FullName);
        var state = reloaded.GetNotesVersions(s.Id);
        Assert.Equal("b", state.Active!.ResolveUserNote(s, 1)!.Id);
        Assert.Equal("a", state.Find(first.Id)!.ResolveUserNote(s, 1)!.Id);
        Assert.Equal([1, 2], state.Find(first.Id)!.Notes.Conclusions.Single().UserNoteRefs);
        Assert.True(reloaded.TryCommitNotes(s.Id, new MeetingNotes { Summary = "替换" }, default));
        Assert.Null(reloaded.GetNotesVersions(s.Id).Active!.ResolveUserNote(s, 1));
    }
}
