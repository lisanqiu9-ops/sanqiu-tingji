namespace SanqiuTingji.Tests;

public sealed class NotesCommitTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SavedMeansReadableBeforeAnyDelayedWriterRuns(bool blockDiskWrite)
    {
        using var tmp = Directory.CreateTempSubdirectory("notes-commit-").AsTempFolder();
        var store = new SessionStore(tmp.FullName);
        var s = store.Begin();
        s.Lines = Enumerable.Range(1, 1291).Select(i => new TranscriptLine { Id = $"L{i}", Src = "模拟会议讨论。" }).ToList();
        s.Notes = new MeetingNotes { Summary = "旧稿" };
        store.SaveNow(s.Id);
        if (blockDiskWrite) Directory.CreateDirectory(Path.Combine(store.Folder(s.Id), "session.json.notes.tmp"));
        var saved = store.TryCommitNotes(s.Id, new MeetingNotes { Summary = "新稿" }, default);
        Assert.Equal(!blockDiskWrite, saved);
        var disk = new SessionStore(tmp.FullName).Snapshot(s.Id)!;
        Assert.Equal(1291, disk.Lines.Count);
        Assert.Equal(blockDiskWrite ? "旧稿" : "新稿", disk.Notes!.Summary);
        Assert.Equal(disk.Notes.Summary, s.Notes!.Summary);
    }
}

internal static class NotesTempFolder
{
    internal sealed record Folder(DirectoryInfo Dir) : IDisposable
    {
        public string FullName => Dir.FullName;
        public void Dispose() => Dir.Delete(true);
    }
    internal static Folder AsTempFolder(this DirectoryInfo dir) => new(dir);
}
