using System.Text.Json;
using static SanqiuTingji.TranscriptPolish;

namespace SanqiuTingji.Tests;

public sealed class TranscriptPolishSafetyTests
{
    private const string Source = "核对接扣文档。";
    private const string Fixed = "核对接口文档。";

    private static Session Meeting(SessionStore store, int count = 1, Action<List<TranscriptLine>>? setup = null)
    {
        var s = store.Begin();
        s.Lines = Enumerable.Range(1, count).Select(i => new TranscriptLine
        {
            Id = $"line-{i}", T = i, Src = Source, Speaker = "them",
        }).ToList();
        setup?.Invoke(s.Lines);
        store.End();
        return s;
    }

    private static string Reply(params (int Row, string Text)[] edits) =>
        JsonSerializer.Serialize(new { edits = edits.Select(e => new { id = $"L{e.Row}", text = e.Text }) });

    [Fact]
    public void ChunksFreezeInputsAndRejectAmbiguousIdsAndRepeatedProperties()
    {
        var s = new Session { Lines = [new() { Id = "a", Src = Source }, new() { Id = "b", Src = Source }] };
        var chunk = Assert.Single(BuildChunks(s));
        s.Lines[0].Src = "人工改动";
        Assert.Equal(Source, Assert.Single(ParseEdits(Reply((1, Fixed)), chunk.Targets)!).Before);
        Assert.Empty(ParseEdits(Reply((1, Fixed), (1, "另一说法")), chunk.Targets)!);
        Assert.Empty(ParseEdits(Reply((1, Fixed)), [("L1", s.Lines[0]), ("l1", s.Lines[1])])!);
        Assert.Empty(ParseEdits(Reply((1, Fixed)), [("L1", s.Lines[0]), ("L2", s.Lines[0])])!);
        Assert.Null(ParseEdits("""{"edits":[{"id":"L1","id":"L2","text":"替换"}]}""", chunk.Targets));
        Assert.Null(ParseEdits("""{"edits":[],"edits":[]}""", chunk.Targets));
    }

    [Fact]
    public async Task DuplicateLineIdsAcrossChunksAndForeignTagsCannotTargetAnotherLine()
    {
        using var tmp = Directory.CreateTempSubdirectory().AsTempFolder();
        var store = new SessionStore(tmp.FullName);
        var s = Meeting(store, 47, lines => lines[45].Id = lines[0].Id);
        var call = 0;
        var result = await PolishWithRunnerAsync(store, s.Id, (_, _) => Task.FromResult(++call == 1
            ? Reply((1, Fixed), (2, Fixed), (47, "越段修改"))
            : Reply((2, "改写前文"), (46, Fixed), (47, Fixed))));
        Assert.Equal(2, result.EditedCount);
        Assert.Equal(4, result.RejectedCount);
        Assert.Equal(2, result.ConflictCount);
        Assert.Equal(Source, s.Lines[0].Src);
        Assert.Equal(Source, s.Lines[45].Src);
        Assert.Equal(Fixed, s.Lines[1].Src);
        Assert.Equal(Fixed, s.Lines[46].Src);
    }

    [Fact]
    public async Task OnlyUnchangedTargetsAreWrittenEvenWhenLaterChunksHaveNotStarted()
    {
        using var tmp = Directory.CreateTempSubdirectory().AsTempFolder();
        var store = new SessionStore(tmp.FullName);
        var s = Meeting(store, 46, lines =>
        {
            lines[4].ManuallyEdited = true;
            lines[5].RawSrc = "旧版本精校前文本";
            lines[6].Fixes = [new() { From = "误", To = "正" }];
        });
        var call = 0;
        var result = await PolishWithRunnerAsync(store, s.Id, (_, _) =>
        {
            if (++call == 2) return Task.FromResult(Reply((46, Fixed)));
            store.Mutate(s.Id, current =>
            {
                current.Lines[0].Src = "人工改动";
                current.Lines[1] = current.Lines[1].Clone();
                current.Lines[2].T++;
                current.Lines[6].Fixes![0].To = "改";
                current.Lines[45].Src = "后来手改";
                current.Lines.Add(current.Lines[7].Clone());
            });
            return Task.FromResult(Reply((1, Fixed), (2, Fixed), (3, Fixed), (4, Fixed), (7, Fixed), (8, Fixed)));
        });
        Assert.False(result.Success);
        Assert.Equal(1, result.EditedCount);
        Assert.Equal(7, result.ConflictCount);
        Assert.Equal(1, call); // The next chunk is already stale: never send its original text.
        Assert.Equal(1, result.FailedChunkCount);
        Assert.Null(result.Retry);
        Assert.Equal(Fixed, s.Lines[3].Src);
        Assert.Equal("人工改动", s.Lines[0].Src);
        Assert.Equal("后来手改", s.Lines[45].Src);
        Assert.Equal(1, RestoreOriginal(store, s.Id));
        Assert.Equal(Source, s.Lines[5].Src);
        Assert.Equal("旧版本精校前文本", s.Lines[5].RawSrc);
    }

    [Theory]
    [InlineData("预算为1,000.50元", "预算为10,000.50元")]
    [InlineData("预算五万元", "预算五美元")]
    [InlineData("费用壹佰万元", "费用贰佰万元")]
    [InlineData("批准三万", "批准五万")]
    [InlineData("不同意付3万", "不同意付5万")]
    [InlineData("明年交付", "后年交付")]
    [InlineData("价格 50 元/台", "价格 50 元/套")]
    [InlineData("交付日期 2026-02-03", "交付日期 2026-03-02")]
    [InlineData("下周五交付", "本周五交付")]
    [InlineData("甲方不付款，乙方付款", "甲方付款，乙方不付款")]
    [InlineData("6月1日之前交付", "6月1日之后交付")]
    [InlineData("交付两批", "交付三批")]
    [InlineData("调整为 5%", "调整为 5‰")]
    [InlineData("上调百分之三", "上调千分之三")]
    [InlineData("共有10台设备", "共有10套设备")]
    [InlineData("容量 10 MW", "容量 10 mW")]
    [InlineData("计价单位为公斤", "计价单位为吨")]
    [InlineData("温度为−12°C", "温度为12°C")]
    [InlineData("本次通过验收", "本次未通过验收")]
    [InlineData("同意不付款", "不同意付款")]
    [InlineData("没有问题", "有问题")]
    [InlineData("We can't ship", "We can ship")]
    public void ChangesOfKeyFactsNeedReview(string before, string after) => Assert.True(ChangesKeyFacts(before, after));

    [Fact]
    public async Task ReviewIsBoundToMeetingGenerationAndExactLineAndCannotBeReplayed()
    {
        using var tmp = Directory.CreateTempSubdirectory().AsTempFolder();
        var store = new SessionStore(tmp.FullName);
        var s = Meeting(store, 4);
        var other = Meeting(store);
        var result = await PolishWithRunnerAsync(store, s.Id, (_, _) => Task.FromResult(
            Reply((1, "核对3份文档。"), (2, "不核对文档。"), (3, "核对4份文档。"), (4, Fixed))));
        Assert.Equal(1, result.EditedCount);
        Assert.Equal(3, result.Suggestions.Count);
        var first = result.Suggestions[0];
        Assert.Equal(("line-1", "L1", 1d, Source, "核对3份文档。"), (first.LineId, first.Tag, first.T, first.Before, first.After));
        Assert.Equal(Source, s.Lines[0].Src);
        Assert.Null(s.Lines[0].RawSrc);
        Assert.False(ApplySuggestion(store, other.Id, first).Success);
        Assert.False(ApplySuggestion(new SessionStore(tmp.FullName), s.Id, first).Success);
        store.Mutate(s.Id, current => current.Lines[1].Src = "手动保留");
        Assert.Equal(1, ApplySuggestion(store, s.Id, result.Suggestions[1]).ConflictCount);
        Assert.True(ApplySuggestion(store, s.Id, first).Success);
        Assert.Equal(1, ApplySuggestion(store, s.Id, first).ConflictCount);
        Assert.Equal(first.After, new SessionStore(tmp.FullName).Get(s.Id)!.Lines[0].Src);
        Assert.Equal(2, UndoLast(store, s.Id).EditedCount);
        Assert.False(ApplySuggestion(store, s.Id, result.Suggestions[2]).Success);
        Assert.Equal("手动保留", s.Lines[1].Src);
        Assert.Equal(Source, s.Lines[0].Src);
    }

    [Fact]
    public async Task UndoSurvivesRestartAndOnlyTouchesLatestPassWithoutErasingManualWork()
    {
        using var tmp = Directory.CreateTempSubdirectory().AsTempFolder();
        var store = new SessionStore(tmp.FullName);
        var s = Meeting(store, 4);
        await PolishWithRunnerAsync(store, s.Id, (_, _) => Task.FromResult(Reply((1, Fixed), (2, Fixed))));
        await PolishWithRunnerAsync(store, s.Id, (_, _) => Task.FromResult(Reply((1, "核查接口文档。"), (3, Fixed), (4, Fixed))));
        store.Mutate(s.Id, current =>
        {
            current.Lines[2].Src = "用户又改了内容";
            current.Lines[3].ManuallyEdited = true;
        });
        Assert.True(store.TrySaveNow(s.Id));
        var reopened = new SessionStore(tmp.FullName);
        Assert.Equal(1, UndoableLineCount(reopened.Get(s.Id)));
        var undone = UndoLast(reopened, s.Id);
        Assert.Equal(1, undone.EditedCount);
        Assert.Equal(2, undone.ConflictCount);
        var disk = new SessionStore(tmp.FullName).Get(s.Id)!;
        Assert.Equal(Fixed, disk.Lines[0].Src);
        Assert.Equal(Source, disk.Lines[0].RawSrc);
        Assert.Equal(Fixed, disk.Lines[1].Src);
        Assert.Equal("用户又改了内容", disk.Lines[2].Src);
        Assert.Equal(Fixed, disk.Lines[3].Src);
        Assert.Equal(0, UndoableLineCount(disk));
        Assert.Equal(2, RestoreOriginal(reopened, s.Id));
        Assert.Equal("用户又改了内容", reopened.Get(s.Id)!.Lines[2].Src);
    }

    [Fact]
    public async Task ParseAndRunnerFailuresRetryOnlyFailedFrozenChunksWithoutOverwritingSubsequentChanges()
    {
        using var tmp = Directory.CreateTempSubdirectory().AsTempFolder();
        var store = new SessionStore(tmp.FullName);
        var s = Meeting(store, 91);
        var prompts = new List<string>();
        var result = await PolishWithRunnerAsync(store, s.Id, (prompt, _) =>
        {
            prompts.Add(prompt);
            return prompts.Count switch
            {
                1 => Task.FromResult(Reply((45, Fixed))), // Context for the next chunk.
                2 => Task.FromResult("""{"edits":[{"text":"bad"}]}"""),
                _ => throw new IOException("sensitive runner output"),
            };
        });
        Assert.False(result.Success);
        Assert.DoesNotContain("sensitive runner output", result.Message);
        Assert.Equal((3, 1, 2, 1), (result.ChunkCount, result.CompletedChunkCount, result.FailedChunkCount, result.EditedCount));
        Assert.NotNull(result.Retry);
        var retried = new List<string>();
        var retry = await RetryFailedAsync(store, s.Id, result.Retry!, (prompt, _) =>
        {
            retried.Add(prompt);
            if (retried.Count == 1) store.Mutate(s.Id, current => current.Lines[45].Src = "重试中人工改动");
            return Task.FromResult(retried.Count == 1 ? Reply((46, Fixed), (47, Fixed)) : Reply((91, Fixed)));
        });
        Assert.Equal(prompts.Skip(1), retried);
        Assert.Equal(2, retry.EditedCount);
        Assert.Equal(1, retry.ConflictCount);
        Assert.Null(retry.Retry);
        Assert.Equal("重试中人工改动", s.Lines[45].Src);
        var replay = await RetryFailedAsync(store, s.Id, result.Retry!, (_, _) => throw new Exception());
        Assert.False(replay.Success);
        Assert.Null(replay.Retry);
        Assert.Equal(3, UndoLast(store, s.Id).EditedCount);
    }

    [Fact]
    public async Task InitialSendGuardRejectsHttpResendAndLaterChunksAfterNoteDeletion()
    {
        using var tmp = Directory.CreateTempSubdirectory().AsTempFolder();
        var store = new SessionStore(tmp.FullName);
        var s = Meeting(store, 46);
        var note = store.AddUserNote(s.Id, "退避期间删除的手记")!;
        var sends = new List<bool>();
        var result = await PolishGuardedAsync(store, s.Id, (_, canSend, _) =>
        {
            sends.Add(canSend());
            store.DeleteUserNote(s.Id, note.Id);
            sends.Add(canSend()); // Same request after a simulated 429 backoff.
            throw new InvalidOperationException();
        });
        Assert.Equal(new[] { true, false }, sends);
        Assert.False(result.Success);
        Assert.Equal(2, result.FailedChunkCount);
        Assert.Null(result.Retry);
    }

    [Theory]
    [InlineData("delete-note")]
    [InlineData("edit-note")]
    [InlineData("delete-term")]
    [InlineData("edit-term-note")]
    [InlineData("context")]
    [InlineData("target")]
    [InlineData("delete-line")]
    public async Task RetryDoesNotResendRemovedOrChangedPromptInput(string change)
    {
        using var tmp = Directory.CreateTempSubdirectory().AsTempFolder();
        var store = new SessionStore(tmp.FullName);
        var s = Meeting(store, 46);
        var note = store.AddUserNote(s.Id, "手记内容")!;
        var glossary = new Glossary(Path.Combine(tmp.FullName, "glossary.json"));
        var term = new GlossaryTerm { Text = "术语样本", Note = "术语原备注" };
        glossary.Save(term);
        var prompts = new List<string>();
        var result = await PolishWithRunnerAsync(store, s.Id, (prompt, _) =>
        {
            prompts.Add(prompt);
            return Task.FromResult(prompts.Count == 1 ? Reply((1, "核对两份文档。")) : "bad");
        }, glossary);
        Assert.Contains(term.Note, prompts[1]);
        Assert.True(CanRetry(store, s.Id, result.Retry!, prompts[1]));
        switch (change)
        {
            case "delete-term": glossary.Remove(term.Id); break;
            case "edit-term-note": term.Note = "术语新备注"; glossary.Save(term); break;
            case "delete-note": Assert.True(store.DeleteUserNote(s.Id, note.Id)); break;
            case "edit-note": Assert.True(store.UpdateUserNote(s.Id, note.Id, "手记更正")); break;
            case "context": store.Mutate(s.Id, current => current.Lines[44].Src = "改前文"); break;
            case "target": store.Mutate(s.Id, current => current.Lines[45].Src = "改本段"); break;
            case "delete-line": store.Mutate(s.Id, current => current.Lines.RemoveAt(45)); break;
        }
        Assert.False(CanRetry(store, s.Id, result.Retry!, prompts[1]));
        var retry = await RetryFailedAsync(store, s.Id, result.Retry!, (prompt, _) =>
        {
            prompts.Add(prompt);
            return Task.FromResult(Reply());
        });
        Assert.Equal(2, prompts.Count);
        Assert.False(retry.Success);
        Assert.Equal(1, retry.FailedChunkCount);
        Assert.Null(retry.Retry);
        Assert.True(ApplySuggestion(store, s.Id, Assert.Single(result.Suggestions)).Success);
    }

    [Fact]
    public async Task CancellationKeepsCompletedChunksButDiscardsLateResponseAndCanResume()
    {
        using var tmp = Directory.CreateTempSubdirectory().AsTempFolder();
        var store = new SessionStore(tmp.FullName);
        var s = Meeting(store, 91);
        using var cts = new CancellationTokenSource();
        var calls = 0;
        var result = await PolishWithRunnerAsync(store, s.Id, (_, _) =>
        {
            if (++calls == 1) return Task.FromResult(Reply((1, Fixed)));
            cts.Cancel();
            return Task.FromResult(Reply((46, Fixed)));
        }, ct: cts.Token);
        Assert.False(result.Success);
        Assert.True(result.Cancelled);
        Assert.Equal((2, 1, 2), (calls, result.EditedCount, result.FailedChunkCount));
        Assert.Equal(Source, s.Lines[45].Src);
        Assert.Equal(Fixed, new SessionStore(tmp.FullName).Get(s.Id)!.Lines[0].Src);
        var retry = await RetryFailedAsync(store, s.Id, result.Retry!, (_, _) => Task.FromResult(Reply()));
        Assert.True(retry.Success);
        Assert.Equal(2, retry.CompletedChunkCount);
    }

    [Theory]
    [InlineData("bad json")]
    [InlineData("{\"edits\":[null]}")]
    [InlineData("{\"edits\":[{\"id\":\"L1\",\"text\":\"错段\"}]}")]
    [InlineData(null)]
    public async Task FailedChunkCannotReportCleanTranscriptEvenIfNothingWasApplied(string? reply)
    {
        using var tmp = Directory.CreateTempSubdirectory().AsTempFolder();
        var store = new SessionStore(tmp.FullName);
        var s = Meeting(store, 46);
        var calls = 0;
        var result = await PolishWithRunnerAsync(store, s.Id, (_, _) =>
            ++calls == 1 ? Task.FromResult(Reply()) : Task.FromResult(reply ?? throw new TimeoutException()));
        Assert.False(result.Success);
        Assert.Equal((0, 1, 1), (result.EditedCount, result.CompletedChunkCount, result.FailedChunkCount));
        Assert.Equal(1, result.Retry!.ChunkCount);
        Assert.False(store.HasPendingSave(s.Id));
    }

    [Fact]
    public async Task NewGenerationInvalidatesStaleRetriesAndInFlightResponsesEvenWithIdenticalText()
    {
        using var tmp = Directory.CreateTempSubdirectory().AsTempFolder();
        var store = new SessionStore(tmp.FullName);
        var s = Meeting(store);
        var failed = await PolishWithRunnerAsync(store, s.Id, (_, _) => Task.FromResult("bad JSON"));
        var late = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var old = PolishWithRunnerAsync(store, s.Id, (_, _) => late.Task);
        var newest = await PolishWithRunnerAsync(store, s.Id, (_, _) => Task.FromResult(Reply()));
        late.SetResult(Reply((1, Fixed)));
        Assert.True(newest.Success);
        Assert.False((await old).Success);
        var called = false;
        var stale = await RetryFailedAsync(store, s.Id, failed.Retry!, (_, _) => { called = true; return Task.FromResult(Reply()); });
        Assert.False(called);
        Assert.False(stale.Success);
        Assert.Equal(Source, s.Lines[0].Src);
    }

    [Fact]
    public async Task SaveFailureLeavesDirtyMemoryForStoreRetryNotAnotherAiRun()
    {
        using var tmp = Directory.CreateTempSubdirectory().AsTempFolder();
        var deny = false;
        var store = new SessionStore(tmp.FullName, (file, bytes) =>
        {
            if (deny) throw new IOException();
            File.WriteAllBytes(file, bytes);
        });
        var s = Meeting(store, 2);
        deny = true;
        var result = await PolishWithRunnerAsync(store, s.Id, (_, _) => Task.FromResult(Reply((1, Fixed), (2, "核对两份文档。"))));
        Assert.False(result.Success);
        Assert.True(result.SaveFailed);
        Assert.True(store.HasFailedSave(s.Id));
        Assert.Null(result.Retry);
        Assert.Equal(Fixed, s.Lines[0].Src);
        Assert.Equal(Source, new SessionStore(tmp.FullName).Get(s.Id)!.Lines[0].Src);
        var confirmation = ApplySuggestion(store, s.Id, Assert.Single(result.Suggestions));
        Assert.True(confirmation.SaveFailed);
        Assert.False(confirmation.Success);
        deny = false;
        Assert.True(store.TrySaveNow(s.Id));
        Assert.Equal(2, UndoableLineCount(new SessionStore(tmp.FullName).Get(s.Id)));
        deny = true;
        var undo = UndoLast(store, s.Id);
        Assert.True(undo.SaveFailed);
        Assert.False(undo.Success);
        Assert.True(store.HasPendingSave(s.Id));
        deny = false;
        store.Flush();
        Assert.False(store.HasPendingSave(s.Id));
        Assert.All(new SessionStore(tmp.FullName).LinesOf(s.Id), l => Assert.Equal(Source, l.Src));
    }
}
