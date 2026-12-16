using NAudio.Wave;
using SanqiuTingji.Audio;
using SanqiuTingji.Speech;

namespace SanqiuTingji.Tests;

/// Synthetic PCM only. Drive the controller at the same boundary as ListenEngine.Audio, without
/// starting devices, speech models, or any remote service.
public sealed class RecordingRetentionTests : IDisposable
{
    private readonly DirectoryInfo temp = Directory.CreateTempSubdirectory("sanqiu-retention-");
    private string Library => Path.Combine(temp.FullName, "Sessions");
    private string Raw => Path.Combine(temp.FullName, "Recordings");
    private SessionStore Open() => new(Library) { RecordingDirectory = Raw };
    public void Dispose() => temp.Delete(true);

    private static float[] Tone(int samples = 32000) =>
        Enumerable.Range(0, samples).Select(i => (float)(0.2 * Math.Sin(i * Math.PI / 20))).ToArray();

    private static string Wav(string dir, string stem, int samples = 32000)
    {
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, stem + ".wav");
        using var file = new WaveFileWriter(path, new WaveFormat(16000, 16, 1));
        file.WriteSamples(Tone(samples), 0, samples);
        return path;
    }

    private static MeetingController Controller(SessionStore store, AppSettings settings)
    {
        var ai = new AiClient();
        return new MeetingController(settings, store, new TranslationService(ai), new NotesEngine(ai, store),
            new ListenEngine(null!, null!), () => ["zh-CN"]);
    }

    [Fact]
    public async Task NonSilentMicOnlyMeetingSurvivesWithoutTextAndUsesConsentAtStart()
    {
        var store = Open();
        var settings = new AppSettings { SaveMeetingAudio = true };
        var meeting = Controller(store, settings);
        var statuses = new List<RecordingStatus>();
        meeting.RecordingStatusChanged += (_, status) => statuses.Add(status);
        var id = meeting.BeginSession().Id;
        settings.SaveMeetingAudio = false;
        Assert.True(meeting.KeepsRecording);
        meeting.Record(1, Tone());
        Assert.Empty(MeetingAudioStore.RecoverInterruptedRecordings(store, Raw).SessionIds);
        meeting.Stop();
        await meeting.RecordingCompletion;
        Assert.Equal(new[] { RecordingStatus.Saving, RecordingStatus.Saved }, statuses);
        var disk = Open();
        var saved = Assert.Single(disk.All);
        Assert.False(saved.HasContent);
        Assert.True(saved.HasAudio);
        Assert.NotNull(MeetingAudioStore.FindAudioPath(disk, id));
        Assert.Empty(Directory.GetFiles(Raw, "*.wav", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SilentOrAccidentalMeetingIsDiscarded(bool silent)
    {
        var store = Open();
        var meeting = Controller(store, new AppSettings { SaveMeetingAudio = true });
        meeting.BeginSession();
        meeting.Record(0, silent ? new float[32000] : Tone(500));
        meeting.Stop();
        Assert.Equal(RecordingStatus.Empty, meeting.LastRecordingStatus);
        Assert.Empty(store.All);
        Assert.Empty(Directory.GetFiles(Raw, "*.wav", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task ReviewCacheCannotBecomePlaybackEvenIfSettingChangesOrCleanupIsInterrupted()
    {
        var store = Open();
        var settings = new AppSettings { SaveMeetingAudio = false, RedoSpeakers = true };
        var meeting = Controller(store, settings);
        meeting.Redo = (_, _, _) => null;
        var id = meeting.BeginSession().Id;
        settings.SaveMeetingAudio = true;
        meeting.Record(0, Tone());
        store.Mutate(id, s => s.Lines.Add(new TranscriptLine { Id = "1", Src = "test" }));
        var cache = Path.Combine(Raw, PendingRecording.Review, id + ".wav");
        Assert.True(File.Exists(cache));
        meeting.Stop();
        await meeting.RecordingCompletion;
        Assert.Equal(RecordingStatus.NotRequested, meeting.LastRecordingStatus);
        Assert.False(File.Exists(cache));
        Wav(Path.GetDirectoryName(cache)!, id);
        var legacy = Wav(Raw, "legacy");
        var optedIn = Wav(Path.Combine(Raw, PendingRecording.Keep), "kept");
        var disk = Open();
        var result = MeetingAudioStore.RecoverInterruptedRecordings(disk, Raw, recoverLegacy: false);
        Assert.Equal("kept", Assert.Single(result.SessionIds));
        Assert.Null(MeetingAudioStore.FindAudioPath(disk, id));
        Assert.True(File.Exists(legacy));
        Assert.False(File.Exists(cache));
        Assert.False(File.Exists(optedIn));
    }

    [Fact]
    public async Task SpeakerReviewCannotOverwriteAnEditMadeDuringReview()
    {
        var store = Open();
        var meeting = Controller(store, new AppSettings { SaveMeetingAudio = true, RedoSpeakers = true });
        var reviewed = false;
        var id = "";
        meeting.Redo = (_, _, _) =>
        {
            reviewed = true;
            store.Mutate(id, s => s.Lines[0].Src = "手动修正后的文字");
            return new MeetingRedo.Plan(new()
            {
                ["0"] = [new(0, 1, "你好", "zh-CN", 0), new(1, 2, "好的", "zh-CN", 1)]
            }, 0, 1);
        };
        id = meeting.BeginSession().Id;
        for (int i = 0; i < 4; i++) store.Mutate(id, s => s.Lines.Add(new TranscriptLine
            { Id = i.ToString(), Src = "你好好的", T = i * 2, End = i * 2 + 2 }));
        meeting.Record(0, Tone());
        meeting.Stop();
        await meeting.RecordingCompletion;
        Assert.True(reviewed);
        var lines = store.Get(id)!.Lines;
        Assert.Equal("手动修正后的文字", lines[0].Src);
        Assert.Equal(4, lines.Count);
    }

    [Fact]
    public async Task FailedMixSurvivesReviewAndRestartAndOnlyRecoversOnce()
    {
        var store = Open();
        var meeting = Controller(store, new AppSettings { SaveMeetingAudio = true, RedoSpeakers = true });
        var reviewed = false;
        meeting.Redo = (slice, _, _) => { reviewed = slice(0, 1).Length == 16000; return null; };
        var id = meeting.BeginSession().Id;
        for (var i = 0; i < 4; i++) store.Mutate(id, s => s.Lines.Add(new TranscriptLine { Id = i.ToString(), Src = "test" }));
        meeting.Record(0, Tone());
        var blocked = Directory.CreateDirectory(Path.Combine(store.Folder(id), ".mix-tmp.wav"));
        meeting.Stop();
        await meeting.RecordingCompletion;
        Assert.True(reviewed);
        Assert.Equal(RecordingStatus.RetryPending, meeting.LastRecordingStatus);
        var source = Path.Combine(Raw, PendingRecording.Keep, id + ".wav");
        Assert.True(File.Exists(source));
        var disk = Open();
        var failure = MeetingAudioStore.RecoverInterruptedRecordings(disk, Raw);
        Assert.Equal(id, Assert.Single(failure.FailedSessionIds));
        Assert.True(File.Exists(source));
        Assert.False(disk.Get(id)!.HasAudio);
        blocked.Delete();
        var retry = MeetingAudioStore.RecoverInterruptedRecordings(disk, Raw);
        Assert.Equal(id, Assert.Single(retry.SessionIds));
        Assert.False(File.Exists(source));
        Assert.True(Open().Get(id)!.HasAudio);
        Assert.Equal(0, MeetingAudioStore.RecoverInterruptedRecordings(disk, Raw).RecoveredCount);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(128)]
    public void LockedOrCorruptTargetIsNotACheckpoint(int size)
    {
        var store = Open();
        var id = store.Begin().Id;
        store.End(keepAudio: true);
        var source = Wav(Raw, id);
        var target = Path.Combine(store.Folder(id), MeetingAudioStore.CompressedName);
        File.WriteAllBytes(target, new byte[size]);
        Assert.Null(MeetingAudioStore.FindAudioPath(store, id));
        using (File.Open(target, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var blocked = MeetingAudioStore.RecoverInterruptedRecordings(store, Raw);
            Assert.Equal(1, blocked.FailedCount);
            Assert.True(File.Exists(source));
        }
        Assert.Equal(1, MeetingAudioStore.RecoverInterruptedRecordings(store, Raw).RecoveredCount);
        Assert.NotNull(MeetingAudioStore.FindAudioPath(Open(), id));
        Assert.False(File.Exists(source));
        if (size != 0)
        {
            var backup = Assert.Single(Directory.GetFiles(store.Folder(id), ".audio-backup-*"));
            Assert.Equal(new byte[size], File.ReadAllBytes(backup));
            MeetingAudioStore.DeleteAudio(store, id);
            Assert.False(File.Exists(backup));
        }
    }

    [Fact]
    public void ALeftoverShortChannelDoesNotOverwriteTheLongerCompleteMix()
    {
        var store = Open();
        var id = store.Begin().Id;
        store.End(keepAudio: true);
        var mix = Wav(store.Folder(id), "audio", 64000);
        var saved = File.ReadAllBytes(mix);
        var shortMic = Wav(Raw, id + "-mic", 16000);
        var report = MeetingAudioStore.RecoverInterruptedRecordings(store, Raw);
        Assert.Equal(0, report.FailedCount);
        Assert.False(File.Exists(shortMic));
        Assert.Equal(mix, MeetingAudioStore.FindAudioPath(store, id));
        Assert.Equal(saved, File.ReadAllBytes(mix));
        Assert.True(Open().Get(id)!.HasAudio);
    }

    [Fact]
    public void DeletionFailsBeforeRemovingPlaybackWhenNeitherDiscardNorMarkerWorks()
    {
        var store = Open();
        var id = store.Begin().Id;
        store.End(keepAudio: true);
        var mix = Wav(store.Folder(id), "audio");
        var source = Wav(Raw, id);
        Directory.CreateDirectory(Path.Combine(Raw, id + ".discard"));
        using var held = File.OpenRead(source);
        Assert.Throws<IOException>(() => MeetingAudioStore.DeleteAudio(store, id));
        Assert.True(File.Exists(mix));
        Assert.True(File.Exists(source));
    }

    [Fact]
    public void BulkDeleteOnlyTouchesConfirmedPlayableRecordings()
    {
        var store = Open();
        var first = store.Begin().Id;
        store.End(keepAudio: true);
        var confirmed = Wav(store.Folder(first), "audio");
        var second = store.Begin().Id;
        store.End(keepAudio: true);
        var pending = Wav(Raw, second);
        var stats = MeetingAudioStore.StorageStats(store, out var ids);
        Assert.Equal(1, stats.SessionsWithAudio);
        var third = store.Begin().Id;
        store.End(keepAudio: true);
        var later = Wav(store.Folder(third), "audio");
        Assert.Equal(1, MeetingAudioStore.DeleteAllAudio(store, sessionIds: ids).DeletedCount);
        Assert.False(File.Exists(confirmed));
        Assert.True(File.Exists(later));
        Assert.True(File.Exists(pending));
        MeetingAudioStore.DeleteAllAudio(store);
        Assert.True(File.Exists(pending));
    }

    [Fact]
    public void MetadataFailureDoesNotConsumeSourceEvenWithPlayableOutput()
    {
        var store = Open();
        var id = store.Begin().Id;
        store.End(keepAudio: true);
        var source = Wav(Raw, id);
        Wav(store.Folder(id), "audio");
        using (File.OpenRead(Path.Combine(store.Folder(id), "session.json")))
        {
            Assert.Equal(1, MeetingAudioStore.RecoverInterruptedRecordings(store, Raw).FailedCount);
            Assert.True(File.Exists(source));
        }
        store.Flush();
        var retry = MeetingAudioStore.RecoverInterruptedRecordings(Open(), Raw);
        Assert.Equal(0, retry.FailedCount);
        Assert.False(File.Exists(source));
    }

    [Fact]
    public async Task ParallelRecoveryProcessesAnOrphanOnlyOnce()
    {
        var store = Open();
        Wav(Raw, "crash");
        var reports = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ =>
            Task.Run(() => MeetingAudioStore.RecoverInterruptedRecordings(store, Raw))));
        Assert.Equal(1, reports.Sum(r => r.RecoveredCount));
        Assert.True(Assert.Single(Open().All).HasAudio);
    }

    [Fact]
    public void BusySecondChannelAndShortPlaybackCannotLoseEitherSource()
    {
        var store = Open();
        var id = store.Begin().Id;
        store.End(keepAudio: true);
        var pc = Wav(Raw, id);
        var mic = Wav(Raw, id + "-mic");
        Wav(store.Folder(id), "audio", 8000);
        using (File.OpenRead(mic))
        {
            Assert.Equal(1, MeetingAudioStore.RecoverInterruptedRecordings(store, Raw).FailedCount);
            Assert.True(File.Exists(pc));
            Assert.True(File.Exists(mic));
        }
        Assert.Equal(1, MeetingAudioStore.RecoverInterruptedRecordings(store, Raw).RecoveredCount);
        var path = MeetingAudioStore.FindAudioPath(store, id)!;
        using WaveStream reader = path.EndsWith(".wav") ? new WaveFileReader(path) : new MediaFoundationReader(path);
        Assert.InRange(reader.TotalTime.TotalSeconds, 1.75, 2.25);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ExplicitDeletionDuringReviewPreventsResurrection(bool wholeMeeting)
    {
        var store = Open();
        var id = store.Begin().Id;
        store.End(keepAudio: true);
        var source = Wav(Path.Combine(Raw, PendingRecording.Keep), id);
        using (File.OpenRead(source))
        {
            if (wholeMeeting) store.Delete(id);
            else MeetingAudioStore.DeleteAudio(store, id);
        }
        var disk = Open();
        var result = MeetingAudioStore.RecoverInterruptedRecordings(disk, Raw);
        Assert.Equal(0, result.RecoveredCount);
        Assert.False(File.Exists(source));
        Assert.Null(MeetingAudioStore.FindAudioPath(disk, id));
        Assert.Equal(wholeMeeting, disk.Get(id) == null);
    }

    [Fact]
    public void OrphanedSessionMixRecoversOverCorruptLegacyM4aAndFixesSidebarBadge()
    {
        var store = Open();
        var id = store.Begin().Id;
        store.Mutate(id, s => s.Lines.Add(new TranscriptLine { Id = "1", Src = "测试会议" }));
        store.End();
        var dir = store.Folder(id);
        var corruptM4a = Path.Combine(dir, MeetingAudioStore.CompressedName);
        File.WriteAllBytes(corruptM4a, new byte[4096]);
        var orphanMix = Wav(dir, ".mix-tmp", 32000);

        Assert.False(Directory.Exists(Raw));
        Assert.False(MeetingAudioStore.HasAudioFile(store, id));
        Assert.Null(MeetingAudioStore.FindAudioPath(store, id));
        Assert.True(MeetingAudioStore.HasPendingRecovery(store, Raw));

        var statuses = new List<RecordingStatus>();
        var report = MeetingAudioStore.RecoverInterruptedRecordings(store, Raw, recoverLegacy: false,
            onStatus: (sid, st) => { if (sid == id) statuses.Add(st); });

        Assert.Equal(1, report.RecoveredCount);
        Assert.Equal(0, report.FailedCount);
        Assert.Equal(new[] { RecordingStatus.Saving, RecordingStatus.Saved }, statuses);
        Assert.False(File.Exists(orphanMix));
        Assert.NotNull(MeetingAudioStore.FindAudioPath(Open(), id));
        Assert.True(MeetingAudioStore.HasAudioFile(Open(), id));
        Assert.True(Open().Get(id)!.HasAudio);
        Assert.Single(Directory.GetFiles(dir, ".audio-backup-*"));
        Assert.False(MeetingAudioStore.HasPendingRecovery(Open(), Raw));
        Assert.Equal(0, MeetingAudioStore.RecoverInterruptedRecordings(Open(), Raw, recoverLegacy: false).RecoveredCount);
    }

    [Fact]
    public void HasAudioFileTurnsFalseAfterCommittedFileCorruptsAndGetsProbed()
    {
        var store = Open();
        var id = store.Begin().Id;
        store.Mutate(id, s => s.Lines.Add(new TranscriptLine { Id = "1", Src = "测试" }));
        store.End();
        Assert.True(MeetingAudioStore.SaveFromSamples(store, id, Tone()));
        Assert.True(MeetingAudioStore.HasAudioFile(store, id));

        var path = MeetingAudioStore.FindAudioPath(store, id)!;
        File.WriteAllBytes(path, new byte[512]);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(5));

        Assert.Null(MeetingAudioStore.FindAudioPath(store, id));
        Assert.False(MeetingAudioStore.HasAudioFile(store, id));
    }

    [Fact]
    public void OrphanedSessionMixSurvivesMetadataFailureAndDeletePreventsResurrection()
    {
        var store = Open();
        var id = store.Begin().Id;
        store.Mutate(id, s => s.Lines.Add(new TranscriptLine { Id = "1", Src = "测试" }));
        store.End();
        var orphanMix = Wav(store.Folder(id), ".mix-tmp", 32000);

        using (File.OpenRead(Path.Combine(store.Folder(id), "session.json")))
        {
            var failed = MeetingAudioStore.RecoverInterruptedRecordings(store, Raw, recoverLegacy: false);
            Assert.Equal(1, failed.FailedCount);
            Assert.True(File.Exists(orphanMix));
        }
        store.Flush();
        Assert.True(MeetingAudioStore.DeleteAudio(store, id) > 0);
        Assert.False(File.Exists(orphanMix));
        Assert.Equal(0, MeetingAudioStore.RecoverInterruptedRecordings(Open(), Raw, recoverLegacy: false).RecoveredCount);
        Assert.Null(MeetingAudioStore.FindAudioPath(Open(), id));
    }
}
