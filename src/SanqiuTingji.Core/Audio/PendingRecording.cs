using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace SanqiuTingji.Audio;

public enum RecordingStatus { NotRequested, Empty, Saving, Saved, RetryPending, Failed }

/// A silent input can still produce hours of zero-filled PCM. Count signal as it arrives so Stop
/// doesn't have to scan the entire recording on the UI thread. This is not a speech detector.
internal struct RecordingSignal
{
    private long samples;
    private int audible;
    public readonly bool HasAudio => samples >= 8000 && audible >= 80;

    public void Add(ReadOnlySpan<byte> pcm)
    {
        samples += pcm.Length / 2;
        if (audible >= 80) return;
        foreach (var sample in MemoryMarshal.Cast<byte, short>(pcm))
            if ((sample < -2 || sample > 2) && ++audible >= 80) break;
    }
}

/// The directory records consent before the first sample. A root-level WAV predates this convention.
/// A claim spans capture, background encoding and speaker review (or one recovery attempt).
internal sealed class PendingRecording
{
    internal const string Keep = "keep", Review = "review";
    private static readonly ConcurrentDictionary<string, PendingRecording> Active = new(StringComparer.OrdinalIgnoreCase);
    private readonly string key;
    private readonly string discard;
    private volatile bool cancelled;
    internal readonly string[] Channels;
    internal bool Cancelled => cancelled || File.Exists(discard);

    private PendingRecording(string root, string id, string kind)
    {
        key = Path.GetFullPath(Path.Combine(root, id));
        discard = key + ".discard";
        Channels = ChannelPaths(root, id, kind);
    }

    private static string[] ChannelPaths(string root, string id, string kind) =>
        [Path.Combine(root, kind, id + ".wav"), Path.Combine(root, kind, id + "-mic.wav")];

    internal static PendingRecording? Claim(string root, string id, string kind)
    {
        var item = new PendingRecording(root, id, kind);
        return Active.TryAdd(item.key, item) ? item : null;
    }

    // A reader may have a WAV open. Leave a durable tombstone until even those files are gone.
    // If neither option works, abort deletion before the caller touches the actual meeting.
    internal static void Discard(string root, string id)
    {
        if (string.IsNullOrWhiteSpace(id) || id is "." or ".." || Path.GetFileName(id) != id) return;
        var key = Path.GetFullPath(Path.Combine(root, id));
        var marker = key + ".discard";
        var files = new[] { Keep, Review, "" }.SelectMany(kind => ChannelPaths(root, id, kind)).Where(File.Exists).ToArray();
        if (files.Length != 0 && !File.Exists(marker))
        {
            try { using var file = File.Open(marker, FileMode.CreateNew, FileAccess.Write); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                foreach (var path in files) TryDelete(path);
                if (files.Any(File.Exists)) throw new IOException("Cannot discard the pending recording.", e);
            }
        }
        if (Active.TryGetValue(key, out var active)) active.cancelled = true;
        foreach (var path in files) TryDelete(path);
        if (!files.Any(File.Exists)) TryDelete(marker);
    }

    internal void Release(bool clean)
    {
        try
        {
            if (clean || Cancelled)
                foreach (var path in Channels) TryDelete(path);
        }
        finally { Active.TryRemove(key, out _); }
    }

    internal static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
