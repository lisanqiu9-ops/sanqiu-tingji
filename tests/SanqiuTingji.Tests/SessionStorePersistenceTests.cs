using System.Collections.Concurrent;
using System.Diagnostics;

namespace SanqiuTingji.Tests;

public sealed class SessionStorePersistenceTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FailedFirstMemoCanRetryAfterStopUnlessExplicitlyDiscarded(bool discard)
    {
        using var tmp = Directory.CreateTempSubdirectory("session-draft-retry-").AsTempFolder();
        var store = new SessionStore(tmp.FullName);
        var id = store.Begin().Id;
        var blocker = Directory.CreateDirectory(Path.Combine(store.Folder(id), "session.json.tmp"));
        Assert.Null(store.AddUserNote(id, "第一条", 4));
        store.RetainForRetry(id, true);
        blocker.Delete();
        if (discard) store.RetainForRetry(id, false);
        store.End();
        if (discard) Assert.Null(store.Get(id));
        else
        {
            Assert.NotNull(store.AddUserNote(id, "第一条", 4));
            Assert.Equal(4d, Assert.Single(new SessionStore(tmp.FullName).UserNotesOf(id)).T);
        }
    }

    [Fact]
    public void LockedFileRejectsAllUserNoteEditsAndRetryDoesNotDuplicateTheDraft()
    {
        using var tmp = Directory.CreateTempSubdirectory("session-drafts-").AsTempFolder();
        var store = new SessionStore(tmp.FullName);
        var id = store.Begin().Id;
        var original = store.AddUserNote(id, "原手记", 12)!;
        var file = Path.Combine(store.Folder(id), "session.json");
        var changed = 0;
        store.Changed += () => changed++;
        using (File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.Null(store.AddUserNote(id, "草稿"));
            Assert.False(store.UpdateUserNote(id, original.Id, "修改"));
            Assert.False(store.DeleteUserNote(id, original.Id));
            var kept = Assert.Single(store.UserNotesOf(id));
            Assert.Equal("原手记", kept.Text);
            Assert.Null(kept.UpdatedAt);
            Assert.False(store.HasUnsavedChanges);
            Assert.Equal(0, changed);
            Assert.False(File.Exists(file + ".tmp"));

            // Even a failed manual transaction must leave unrelated pending changes queued.
            store.Mutate(id, s => s.Lines.Add(new() { Src = "新发言" }));
            Assert.Null(store.AddUserNote(id, "草稿"));
            Assert.True(store.HasPendingSave(id));
        }
        store.Flush();
        var disk = new SessionStore(tmp.FullName).Snapshot(id)!;
        Assert.Equal("新发言", Assert.Single(disk.Lines).Src);
        Assert.Equal("原手记", Assert.Single(disk.UserNotes!).Text);
        Assert.NotNull(store.AddUserNote(id, "草稿"));
        Assert.True(store.UpdateUserNote(id, original.Id, "修改"));
        Assert.Equal(new[] { "修改", "草稿" }, new SessionStore(tmp.FullName).UserNotesOf(id).Select(n => n.Text));
        Assert.True(store.DeleteUserNote(id, original.Id));
        Assert.Equal("草稿", Assert.Single(new SessionStore(tmp.FullName).UserNotesOf(id)).Text);
    }

    [Fact]
    public async Task FailedMeetingRetriesAutomaticallyWhileOtherMeetingSavesAndOnlyNotifiesOnce()
    {
        using var tmp = Directory.CreateTempSubdirectory("session-retry-").AsTempFolder();
        var store = new SessionStore(tmp.FullName);
        var a = store.Begin();
        a.Lines.Add(new() { Src = "原发言" });
        store.End();
        var b = store.Begin();
        var failures = new ConcurrentQueue<string>();
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var recovered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        store.SaveFailed += id => { failures.Enqueue(id); failed.TrySetResult(); };
        var blocker = Directory.CreateDirectory(Path.Combine(store.Folder(a.Id), "session.json.tmp"));
        store.Rename(a.Id, "稍后落盘");
        store.Rename(b.Id, "正常落盘");
        Assert.True(store.HasPendingSave(a.Id));
        Assert.False(store.HasFailedSave(a.Id));
        var changes = 0;
        store.Changed += () => { Interlocked.Increment(ref changes); recovered.TrySetResult(); };
        try
        {
            // Let the timer itself encounter the first failure; further failures must not spam the UI.
            await failed.Task.WaitAsync(TimeSpan.FromSeconds(10));
            store.Flush();
            Assert.False(store.TrySaveNow(a.Id));
            Assert.Equal(a.Id, Assert.Single(failures));
            Assert.True(store.HasUnsavedChanges);
            Assert.True(store.HasPendingSave(a.Id));
            Assert.True(store.HasFailedSave(a.Id));
            Assert.False(store.HasPendingSave(b.Id));
            Assert.False(store.HasFailedSave(b.Id));
            var disk = new SessionStore(tmp.FullName);
            Assert.NotEqual("稍后落盘", disk.Get(a.Id)!.Title);
            Assert.Equal("正常落盘", disk.Get(b.Id)!.Title);
        }
        finally { blocker.Delete(); }

        // No more edits or explicit saves after making the file writable.
        await recovered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, Volatile.Read(ref changes));
        Assert.False(store.HasFailedSave(a.Id));
        Assert.False(store.HasUnsavedChanges);
        Assert.Equal("稍后落盘", new SessionStore(tmp.FullName).Get(a.Id)!.Title);

        using (File.Open(Path.Combine(store.Folder(a.Id), "session.json"), FileMode.Open, FileAccess.Read, FileShare.Read))
            store.SaveNow(a.Id);
        Assert.Equal(new[] { a.Id, a.Id }, failures.ToArray());
        Assert.True(store.HasPendingSave(a.Id));
        store.Delete(a.Id);
        store.Flush();
        Assert.False(store.HasUnsavedChanges);
        Assert.False(store.TrySaveNow(a.Id));
        Assert.False(Directory.Exists(store.Folder(a.Id)));
    }

    [Fact]
    public async Task ContinuousInputReachesDiskBeforeTheInputStops()
    {
        using var tmp = Directory.CreateTempSubdirectory("session-stream-").AsTempFolder();
        var store = new SessionStore(tmp.FullName);
        var id = store.Begin().Id;
        var path = Path.Combine(store.Folder(id), "session.json");
        var elapsed = Stopwatch.StartNew();
        var count = 0;
        try
        {
            while (!File.Exists(path) && elapsed.Elapsed < TimeSpan.FromSeconds(6))
            {
                store.Mutate(id, s => s.Lines.Add(new() { Src = $"第{++count}句" }));
                await Task.Delay(100);
            }
            Assert.True(File.Exists(path), "Continuous edits kept postponing the timer.");
            Assert.NotEmpty(new SessionStore(tmp.FullName).LinesOf(id));
            store.Mutate(id, s => s.Lines.Add(new() { Src = "最后一句" }));
        }
        finally { store.Flush(); }
        Assert.Equal(count + 1, new SessionStore(tmp.FullName).LinesOf(id).Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EditsDuringDiskIoRemainPendingWithoutPublishingAnUncommittedNote(bool manual)
    {
        using var tmp = Directory.CreateTempSubdirectory("session-concurrent-").AsTempFolder();
        var staged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        var store = new SessionStore(tmp.FullName, (file, data) =>
        {
            File.WriteAllBytes(file, data);
            staged.TrySetResult();
            if (!resume.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Store gate blocked live edits.");
        });
        var s = store.Begin();
        s.Lines.Add(new() { Src = "之前" });
        var save = Task.Run(() => manual ? store.AddUserNote(s.Id, "手记") != null : store.TrySaveNow(s.Id));
        try
        {
            await staged.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Empty(store.UserNotesOf(s.Id));
            if (!manual) Assert.True(store.HasPendingSave(s.Id));
            store.Mutate(s.Id, session => session.Lines[0].Src = "之后");
        }
        finally { resume.Set(); }
        Assert.True(await save);
        Assert.True(store.HasPendingSave(s.Id));
        var first = new SessionStore(tmp.FullName);
        Assert.Equal("之前", Assert.Single(first.LinesOf(s.Id)).Src);
        Assert.Equal(manual, first.UserNotesOf(s.Id).Count == 1);
        store.Flush();
        Assert.False(store.HasUnsavedChanges);
        var last = new SessionStore(tmp.FullName);
        Assert.Equal("之后", Assert.Single(last.LinesOf(s.Id)).Src);
        Assert.Equal(manual, last.UserNotesOf(s.Id).Count == 1);
    }

    [Fact]
    public void ConflictingNoteMutationRejectsTheStagedDraftInsteadOfOverwritingNewerText()
    {
        using var tmp = Directory.CreateTempSubdirectory("session-conflict-").AsTempFolder();
        Action? beforeCommit = null;
        var store = new SessionStore(tmp.FullName, (file, data) =>
        {
            File.WriteAllBytes(file, data);
            beforeCommit?.Invoke();
        });
        var id = store.Begin().Id;
        var note = store.AddUserNote(id, "原稿")!;
        beforeCommit = () => store.Mutate(id, s => s.UserNotes![0].Text = "并发改动");
        Assert.False(store.UpdateUserNote(id, note.Id, "过期改动"));
        beforeCommit = null;
        Assert.Equal("原稿", Assert.Single(new SessionStore(tmp.FullName).UserNotesOf(id)).Text);
        Assert.Equal("并发改动", Assert.Single(store.UserNotesOf(id)).Text);
        Assert.True(store.HasPendingSave(id));
        store.Flush();
        Assert.Equal("并发改动", Assert.Single(new SessionStore(tmp.FullName).UserNotesOf(id)).Text);
    }

    [Fact]
    public void SerializationFailureIsPendingAndRecoverableOnceTheDataIsCorrected()
    {
        using var tmp = Directory.CreateTempSubdirectory("session-json-").AsTempFolder();
        var store = new SessionStore(tmp.FullName);
        var id = store.Begin().Id;
        store.Mutate(id, s => s.Lines.Add(new() { T = double.NaN, Src = "发言" }));
        Assert.False(store.TrySaveNow(id));
        Assert.True(store.HasPendingSave(id));
        Assert.Null(store.AddUserNote(id, "未保存"));
        store.Mutate(id, s => s.Lines[0].T = 1);
        Assert.True(store.TrySaveNow(id));
        Assert.False(store.HasUnsavedChanges);
        var disk = new SessionStore(tmp.FullName).Get(id)!;
        Assert.Equal(1d, Assert.Single(disk.Lines).T);
        Assert.Null(disk.UserNotes);
    }

    [Fact]
    public void FailedPartialWriteLeavesPreviousVersionIntactAndRetryIncludesNewerNotesTransaction()
    {
        using var tmp = Directory.CreateTempSubdirectory("session-partial-").AsTempFolder();
        var fail = false;
        var store = new SessionStore(tmp.FullName, (file, data) =>
        {
            File.WriteAllBytes(file, fail ? data[..10] : data);
            if (fail) throw new IOException();
        });
        var s = store.Begin();
        s.Lines.Add(new() { Src = "发言" });
        store.SaveNow(s.Id);
        fail = true;
        store.End(recordedSeconds: 25);
        Assert.True(store.HasPendingSave(s.Id));
        Assert.Null(new SessionStore(tmp.FullName).Get(s.Id)!.RecordedSeconds);
        Assert.False(File.Exists(Path.Combine(store.Folder(s.Id), "session.json.tmp")));
        Assert.True(store.TryCommitNotes(s.Id, new MeetingNotes { Summary = "新纪要" }, default));
        fail = false;
        store.Flush();
        var disk = new SessionStore(tmp.FullName).Snapshot(s.Id)!;
        Assert.Equal(25d, disk.RecordedSeconds);
        Assert.Equal("新纪要", disk.Notes!.Summary);
        Assert.False(store.HasUnsavedChanges);
    }

    [Fact]
    public void AudioOnlyOptInRetainsMetadataButDoesNotClaimAudioAndEmptySessionsDoNotResurface()
    {
        using var tmp = Directory.CreateTempSubdirectory("session-recording-").AsTempFolder();
        var store = new SessionStore(tmp.FullName);
        var recording = store.Begin();
        store.End(recordedSeconds: 12.5, keepAudio: true);
        var disk = new SessionStore(tmp.FullName).Get(recording.Id)!;
        Assert.False(disk.HasContent);
        Assert.False(disk.HasAudio);
        Assert.Equal(12.5, disk.RecordedSeconds);
        Assert.NotNull(disk.EndedAt);

        var empty = store.Begin();
        store.Rename(empty.Id, "误触");
        Assert.True(store.HasPendingSave(empty.Id));
        store.End();
        store.Flush();
        Assert.False(store.HasUnsavedChanges);
        Assert.Null(store.Get(empty.Id));
        Assert.False(Directory.Exists(store.Folder(empty.Id)));
        Assert.Equal(recording.Id, Assert.Single(new SessionStore(tmp.FullName).All).Id);
    }
}
