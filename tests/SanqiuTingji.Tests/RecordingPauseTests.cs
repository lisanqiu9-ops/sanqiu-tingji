using System.Text.Json;
using SanqiuTingji.Audio;
using Xunit;

namespace SanqiuTingji.Tests;

public class RecordingPauseTests
{
    [Fact]
    public void ResumeContinuesOnThePlaybackTimelineWithoutPrivateAudioOrSilence()
    {
        var input = new RecordingInput();
        input.Feed([1, 2], false);
        input.SetPaused(true);
        input.Feed([99, 99, 99], false);
        input.SetPaused(true);
        Assert.Equal(2L, input.Samples);
        input.SetPaused(false);
        input.SetPaused(false);
        input.Feed([3], false);
        input.SetPaused(true);
        input.Feed([98], false);
        input.CompleteAdding();  // stopping while paused drains the tail, without reopening input
        input.SetPaused(false);
        input.Feed([97], false);
        var items = input.Read(default).ToList();
        Assert.Collection(items, x => Assert.Equal(new float[] { 1, 2 }, x), Assert.Null,
            x => Assert.Equal(new float[] { 3 }, x), Assert.Null);
        Assert.Equal(3L, input.Samples);
        Assert.True(input.IsCompleted);
    }

    [Fact]
    public void DifferentDevicePacketBoundariesResumeAtTheSameMixedSample()
    {
        var pc = new RecordingInput();
        var mic = new RecordingInput();
        pc.Feed([1, 2, 3], false);
        mic.Feed([4], false);
        pc.SetPaused(true);
        mic.SetPaused(true);
        mic.Feed([99], false);
        var position = Math.Max(pc.Samples, mic.Samples);
        pc.SetPaused(false, position);
        mic.SetPaused(false, position);
        pc.Feed([7], false);
        mic.Feed([8], false);
        pc.CompleteAdding();
        mic.CompleteAdding();
        float[] Render(RecordingInput q) => q.Read(default).Where(x => x != null).SelectMany(x => x!).ToArray();
        Assert.Equal(new float[] { 1, 2, 3, 7 }, Render(pc));
        Assert.Equal(new float[] { 4, 0, 0, 8 }, Render(mic));
        Assert.Equal(4L, mic.Samples);
    }

    [Fact]
    public void AFullLiveQueueCannotDropTheTrailingSentenceBoundary()
    {
        var input = new RecordingInput(1);
        input.Feed([1], false);
        input.Feed([2], false); // overloaded: not part of playback time
        input.SetPaused(true);
        input.CompleteAdding();
        Assert.Collection(input.Read(default), x => Assert.Equal(new float[] { 1 }, x), Assert.Null);
        Assert.Equal(1L, input.Samples);
    }

    [Fact]
    public void FinishedDurationIsSeparateFromRealMeetingTimesAndOldRecordsStillLoad()
    {
        var start = new DateTime(2026, 1, 2, 8, 0, 0, DateTimeKind.Utc);
        var s = new Session { StartedAt = start, EndedAt = start.AddMinutes(3) };
        Assert.Equal(TimeSpan.FromMinutes(3), s.Duration);
        s.RecordedSeconds = 17.125;
        var saved = JsonSerializer.Deserialize<Session>(JsonSerializer.Serialize(s, Json.Options), Json.Options)!;
        Assert.Equal(s.EndedAt, saved.EndedAt);
        Assert.Equal(TimeSpan.FromSeconds(17.125), saved.Duration);
    }
}
