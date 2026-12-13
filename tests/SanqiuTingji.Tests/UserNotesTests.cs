using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace SanqiuTingji.Tests;

public sealed class UserNotesTests
{
    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "sanqiu-usernotes-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Theory]
    [InlineData("")]
    [InlineData("duplicate")]
    public void AmbiguousLegacyIdsNeverEditOrDeleteAnotherMemo(string key)
    {
        using var folder = Directory.CreateTempSubdirectory("memo-id-").AsTempFolder();
        var store = new SessionStore(folder.FullName);
        var id = store.Begin().Id;
        store.Mutate(id, s => s.UserNotes = [new() { Id = key, Text = "甲" }, new() { Id = key, Text = "乙" }]);
        store.End();
        Assert.False(store.UpdateUserNote(id, key, "丙"));
        Assert.False(store.DeleteUserNote(id, key));
        Assert.Equal(new[] { "甲", "乙" }, new SessionStore(folder.FullName).UserNotesOf(id).Select(n => n.Text));
    }

    [Fact]
    public void UserNotesCrudPersistsAndReloadsCleanly()
    {
        var dir = TempDir();
        try
        {
            var store = new SessionStore(dir);
            var s = store.Begin();
            s.Lines.Add(new TranscriptLine { Id = "L1", T = 10, Src = "先讨论台区源荷预测指标" });
            store.End();

            var n1 = store.AddUserNote(s.Id, "  准确率验收底线 ≥ 92%  ", 125.4);
            var n2 = store.AddUserNote(s.Id, "会后群里确认下周三提交终稿");
            Assert.NotNull(n1);
            Assert.NotNull(n2);
            Assert.Equal("准确率验收底线 ≥ 92%", n1!.Text);
            Assert.Equal(125.4, n1.T);
            Assert.Null(n2!.T);
            Assert.Null(store.AddUserNote(s.Id, "   "));

            // Snapshot isolates callers from live mutations.
            var snap = store.Snapshot(s.Id)!;
            Assert.Equal(2, snap.UserNotes?.Count);
            snap.UserNotes![0].Text = "mutated copy";
            Assert.Equal("准确率验收底线 ≥ 92%", store.UserNotesOf(s.Id)[0].Text);

            // Update persists immediately.
            Assert.True(store.UpdateUserNote(s.Id, n1.Id, "准确率验收底线 ≥ 92.5%"));
            Assert.False(store.UpdateUserNote(s.Id, n1.Id, "   "));

            // Reload from disk verifies atomic persistence.
            var reloaded = new SessionStore(dir).Get(s.Id)!;
            Assert.Equal(2, reloaded.UserNotes?.Count);
            Assert.Equal("准确率验收底线 ≥ 92.5%", reloaded.UserNotes![0].Text);
            Assert.Equal(125.4, reloaded.UserNotes[0].T);
            Assert.NotNull(reloaded.UserNotes[0].UpdatedAt);

            // Deleting all notes removes the array cleanly (null in JSON).
            Assert.True(store.DeleteUserNote(s.Id, n1.Id));
            Assert.True(store.DeleteUserNote(s.Id, n2.Id));
            var afterDelete = new SessionStore(dir).Get(s.Id)!;
            Assert.Null(afterDelete.UserNotes);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void EndingSessionWithOnlyUserNotesPreservesMeeting()
    {
        var dir = TempDir();
        try
        {
            var store = new SessionStore(dir);
            var s = store.Begin();
            store.AddUserNote(s.Id, "线下未开麦：确认由营销部和财务部联合签批", 42);
            store.End();

            var loaded = new SessionStore(dir).Get(s.Id);
            Assert.NotNull(loaded);
            Assert.Empty(loaded!.Lines);
            Assert.Single(loaded.UserNotes!);
            Assert.True(loaded.HasContent);

            // Truly empty session (no lines, no user notes) is still dropped.
            var empty = store.Begin();
            store.End();
            Assert.Null(store.Get(empty.Id));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void SessionSearchMatchesUserNotes()
    {
        var s = new Session
        {
            Id = "20261208-160400",
            Title = "台区源荷预测优化二版评审",
            StartedAt = DateTime.UtcNow,
            Lines = [new TranscriptLine { Id = "L1", T = 5, Src = "先看一下基本情况" }],
            UserNotes = [new UserNote { Id = "n1", T = 120, Text = "确认 10kV 分布式光伏台区边界" }],
        };

        Assert.True(SessionSearch.Matches(s, "分布式光伏"));
        Assert.False(SessionSearch.Matches(s, "无关关键词"));
    }

    [Fact]
    public void SourceHashMatchesLegacyWhenEmptyAndDetectsUserNoteEdits()
    {
        var dir = TempDir();
        try
        {
            var store = new SessionStore(dir);
            var s = store.Begin();
            s.Lines.Add(new TranscriptLine { Id = "L1", T = 10, Src = "测试语音一" });
            store.End();

            var legacyHash = SessionStore.ComputeTranscriptHash(s.Lines);
            Assert.Equal(legacyHash, SessionStore.ComputeSourceHash(s.Lines, null));
            Assert.Equal(legacyHash, SessionStore.ComputeSourceHash(s.Lines, []));

            var notes = new MeetingNotes
            {
                Summary = "概要",
                Conclusions = [new NoteItem { Text = "结论" }],
                Final = true,
                UpdatedAt = DateTime.UtcNow,
            };
            var meta = new NoteVersionMeta(NoteVersionSource.Cloud, "DeepSeek", "general", "通用会议");
            Assert.True(store.TryCommitNotesVersion(s.Id, notes, meta, keepExistingActive: true, CancellationToken.None, out var v1, out _));
            Assert.Null(v1!.UserNoteCount);
            Assert.False(v1.IsTranscriptStale(SessionStore.ComputeSourceHash(s.Lines, null)));

            // Adding a user note invalidates source hash so UI surfaces update hint.
            var added = store.AddUserNote(s.Id, "财务与材料支付归口合并", 90)!;
            var snapAfterAdd = store.Snapshot(s.Id)!;
            var hashWithNote = SessionStore.ComputeSourceHash(snapAfterAdd.Lines, snapAfterAdd.UserNotes);
            Assert.True(v1.IsTranscriptStale(hashWithNote));

            // New version records UserNoteCount and matches the new source hash.
            Assert.True(store.TryCommitNotesVersion(s.Id, notes, meta, keepExistingActive: true, CancellationToken.None, out var v2, out _));
            Assert.Equal(1, v2!.UserNoteCount);
            Assert.False(v2.IsTranscriptStale(hashWithNote));

            // Editing the user note changes hash again.
            store.UpdateUserNote(s.Id, added.Id, "财务与材料支付合并走单张签批单");
            var snapAfterEdit = store.Snapshot(s.Id)!;
            Assert.True(v2.IsTranscriptStale(SessionStore.ComputeSourceHash(snapAfterEdit.Lines, snapAfterEdit.UserNotes)));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void PromptBuildAndParseSupportDualEvidenceWithoutConfusingNWithL()
    {
        var lines = new List<TranscriptLine>
        {
            new() { Id = "L1", T = 10, Src = "最终交的是唯一的财务，材料支付不了我" },
            new() { Id = "L2", T = 400, Src = "下周大家再核对一次" },
        };
        var userNotes = new List<UserNote>
        {
            new() { Id = "u1", T = 120, Text = "财务和材料支付归口合并，营销部与财务部联合走一张签批单" },
            new() { Id = "u2", T = null, Text = "？确认二期试点是否纳管 10kV 分布式光伏台区" },
        };

        var withoutNotes = NotesPrompt.Build(new MeetingNotes(), lines, 0, "Simplified Chinese", final: true);
        Assert.DoesNotContain("User's own notes", withoutNotes);

        var withNotes = NotesPrompt.Build(new MeetingNotes(), lines, 0, "Simplified Chinese", final: true, userNotes: userNotes);
        Assert.Contains("User's own notes", withNotes);
        Assert.Contains("[N1 02:00] 财务和材料支付归口合并", withNotes);
        Assert.Contains("[N2 补充] ？确认二期试点是否纳管 10kV 分布式光伏台区", withNotes);
        Assert.Contains("Respect uncertainty", withNotes);

        var reply = """
            {
              "title": "源荷预测评审",
              "summary": "明确财务签批归口合并，并记录二期试点待确认项。",
              "topics": [
                {
                  "start": 10,
                  "title": "审批归口与试点范围",
                  "summary": "对齐审批流程与二期范围。",
                  "points": [
                    {"text": "营销部与财务部联合走单张签批单", "evidence": ["N1"]},
                    {"text": "确认 10kV 分布式光伏台区纳管边界", "evidence": ["N2"]}
                  ],
                  "evidence": ["L1", "N1"]
                }
              ],
              "conclusions": [
                {"text": "财务和材料支付归口合并", "evidence": ["N1"]}
              ],
              "todos": [
                {"text": "核实二期是否纳管 10kV 分布式光伏台区", "owner": null, "due": null, "evidence": ["N2"]}
              ],
              "terms": []
            }
            """;

        var parsed = NotesPrompt.Parse(
            reply,
            lines.Select(l => l.T).ToList(),
            startedAt: 10,
            template: NoteTemplates.BuiltIn[0],
            userNoteTimes: userNotes.Select(n => n.T).ToList());

        Assert.NotNull(parsed);
        // N1 must resolve to userNoteTimes[0] (120s), NOT lines[0].T (10s)!
        Assert.Equal(120, parsed!.Conclusions[0].T);
        Assert.Equal(1, parsed.Conclusions[0].Support);
        Assert.Equal([1], parsed.Conclusions[0].UserNoteRefs);

        // N2 has null T, so T stays null, Support = 1, and UserNoteRefs = [2].
        Assert.Null(parsed.Todos[0].T);
        Assert.Equal(1, parsed.Todos[0].Support);
        Assert.Equal([2], parsed.Todos[0].UserNoteRefs);

        // Topic point note refs preserved as well.
        Assert.Equal([1], parsed.Topics[0].PointNoteRefs(0));
        Assert.Equal(120, parsed.Topics[0].PointTime(0));
        Assert.Equal([2], parsed.Topics[0].PointNoteRefs(1));
    }

    [Fact]
    public async Task NotesBatchInjectsTimedNotesInMapAndAllNotesInReduce()
    {
        var lines = Enumerable.Range(1, 240).Select(i => new TranscriptLine
        {
            Id = $"L{i}",
            T = i * 10,
            Src = $"第{i}句长会议讨论内容，用于触发分段总结与合并检验：" + new string('数', 110),
        }).ToList();

        var userNotes = new List<UserNote>
        {
            new() { Id = "u1", T = 50, Text = "早期关键指标：综合准确率不低于 92%" },
            new() { Id = "u2", T = 2300, Text = "尾段关键结论：联调测试排在 12月22日" },
            new() { Id = "u3", T = null, Text = "会后补充：王工下周三前提交终稿" },
        };

        var seenPrompts = new List<string>();
        Task<string> FakeChat(string prompt)
        {
            lock (seenPrompts) seenPrompts.Add(prompt);
            return Task.FromResult("""
                {"title":"长会议评审","summary":"已整理本段重点与用户手记。","topics":[{"start":10,"title":"核心指标与排期","summary":"确认指标与联调时间。","points":[{"text":"综合准确率不低于 92%","evidence":["N1"]},{"text":"王工下周三前提交终稿","evidence":["N3"]}],"evidence":["L1","N1"]}],"conclusions":[{"text":"综合准确率不低于 92%","evidence":["N1"]}],"todos":[{"text":"下周三前提交终稿","owner":"王工","due":"12月16日","evidence":["N3"]}],"terms":[]}
                """);
        }

        var result = await NotesBatch.Generate(
            lines,
            "Simplified Chinese",
            names: null,
            template: NoteTemplates.BuiltIn[0],
            start: new DateTime(2026, 12, 8, 8, 0, 0, DateTimeKind.Utc),
            chat: FakeChat,
            finalChat: FakeChat,
            maxPromptChars: NotesBatch.MaxPromptChars,
            userNotes: userNotes);

        Assert.True(seenPrompts.Count >= 3, $"Expected multi-chunk map + reduce calls, got {seenPrompts.Count}");
        // Map chunks receive their local timed user note with original global N# id.
        Assert.Contains(seenPrompts, p => p.Contains("Part 1 of") && p.Contains("[N1 00:50]"));
        Assert.Contains(seenPrompts, p => p.Contains("of a longer meeting") && p.Contains("[N2 38:20]"));
        // Reduce/merge prompt guarantees all 3 user notes (including untimed N3).
        var mergePrompt = seenPrompts.Last(p => p.Contains("Ordered partial notes"));
        Assert.Contains("[N1 00:50]", mergePrompt);
        Assert.Contains("[N2 38:20]", mergePrompt);
        Assert.Contains("[N3 补充]", mergePrompt);

        // Final parsed notes carry N# refs and timestamp from N1.
        Assert.Equal(50, result.Conclusions[0].T);
        Assert.Equal([1], result.Conclusions[0].UserNoteRefs);
        Assert.Equal([3], result.Todos[0].UserNoteRefs);
    }

    [Fact]
    public void NotesWorkshopSupportsPureUserNotesMeetingAndFormalWordStaysClean()
    {
        var session = new Session
        {
            Id = "20261208-180000",
            Title = "线下评审速记",
            StartedAt = new DateTime(2026, 12, 8, 8, 0, 0, DateTimeKind.Utc),
            EndedAt = new DateTime(2026, 12, 8, 8, 30, 0, DateTimeKind.Utc),
            Lines = [],
            UserNotes =
            [
                new UserNote { Id = "u1", T = 300, Text = "验收口径：台区日负荷预测综合准确率 ≥ 92%" },
                new UserNote { Id = "u2", T = null, Text = "草稿备注原文不应直接泄漏到正式Word纪要中" },
            ],
        };

        var pkg = NotesWorkshop.BuildPackage(session, NoteTemplates.BuiltIn[0]);
        Assert.Single(pkg.Chunks);
        Assert.Contains("[N1 05:00]", pkg.Chunks[0].Prompt);
        Assert.Contains("[N2 补充]", pkg.Chunks[0].Prompt);

        var reply = """
            {"title":"线下评审会","summary":"本次评审明确台区日负荷预测验收口径为综合准确率不低于 92%。","topics":[{"start":300,"title":"验收口径","summary":"敲定日负荷预测精度指标。","points":[{"text":"综合准确率 ≥ 92%","evidence":["N1"]}],"evidence":["N1"]}],"conclusions":[{"text":"台区日负荷预测综合准确率 ≥ 92%","evidence":["N1"]}],"todos":[],"terms":[]}
            """;
        var parsed = NotesWorkshop.ParseReply(session, reply, NoteTemplates.BuiltIn[0]);
        Assert.True(parsed.Success);
        Assert.Equal(2, parsed.Notes!.UsedUserNotes);
        Assert.Equal(300, parsed.Notes.Conclusions[0].T);
        Assert.Equal([1], parsed.Notes.Conclusions[0].UserNoteRefs);

        // Formal Word export must stay clean: only structured minutes, never raw user-note draft text or N1 ids.
        session.Notes = parsed.Notes;
        var docxBytes = WordExport.CreateFormalMinutes(session);
        using var ms = new MemoryStream(docxBytes);
        using var zip = new ZipArchive(ms, ZipArchiveMode.Read);
        using var reader = new StreamReader(zip.GetEntry("word/document.xml")!.Open(), Encoding.UTF8);
        var xml = reader.ReadToEnd();
        Assert.Contains("综合准确率", xml);
        Assert.DoesNotContain("草稿备注原文不应直接泄漏到正式Word纪要中", xml);
        Assert.DoesNotContain("[N1", xml);
    }
}
