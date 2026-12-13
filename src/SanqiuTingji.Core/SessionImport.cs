using System.Text.Json;
using SanqiuTingji.Audio;

namespace SanqiuTingji;

public sealed partial class SessionStore
{
    public string Import(Session session)
    {
        if (session.EndedAt == null || session.EndedAt < session.StartedAt || session.Lines.Count == 0)
            throw new ArgumentException("A completed transcript is required", nameof(session));
        // Copy before publishing so the decoder cannot keep changing the saved record.
        var copy = JsonSerializer.Deserialize<Session>(JsonSerializer.Serialize(session, Json.Options), Json.Options)!;
        copy.Id = Guid.NewGuid().ToString("N");
        copy.CreatedAt ??= DateTime.UtcNow;
        var folder = Folder(copy.Id);
        Directory.CreateDirectory(folder);
        try
        {
            var file = Path.Combine(folder, "session.json");
            File.WriteAllText(file + ".tmp", JsonSerializer.Serialize(copy, Json.Options));
            File.Move(file + ".tmp", file);
        }
        catch
        {
            try { Directory.Delete(folder, true); } catch { }
            throw;
        }
        lock (gate)
        {
            sessions.Add(copy);
            sessions.Sort((a, b) => b.StartedAt.CompareTo(a.StartedAt));
        }
        Changed?.Invoke();
        return copy.Id;
    }

    // A private session library (tests, tools) must never clean recordings in the user's library.
    private string? recordingDirectory;
    internal string RecordingDirectory
    {
        get => recordingDirectory ??= root.Equals(Paths.Sessions, StringComparison.OrdinalIgnoreCase)
            ? Paths.Recordings : Path.Combine(root, "recordings");
        set => recordingDirectory = value;
    }

    internal void DiscardPendingRecording(string id) => PendingRecording.Discard(RecordingDirectory, id);

    /// A placeholder is not evidence of playable audio. Only a verified file can set HasAudio.
    public string CreateRecoveredAudioSession(string preferredId, string title, DateTime startedAt, double durationSeconds) =>
        CreateRecoveredAudioSession(preferredId, title, startedAt, durationSeconds, null)!;

    internal string? CreateRecoveredAudioSession(string preferredId, string title, DateTime startedAt, double durationSeconds,
        PendingRecording? pending)
    {
        var id = string.IsNullOrWhiteSpace(preferredId) ? Guid.NewGuid().ToString("N") : preferredId;
        // Delete holds saveWriter through invalidation of the recording. Don't resurrect an orphan
        // from an earlier directory scan, or overwrite a session.json the store couldn't read.
        lock (saveWriter)
        lock (gate)
        {
            if (pending != null && (pending.Cancelled || LiveId == id || !pending.Channels.Any(File.Exists))) return null;
            if (sessions.FirstOrDefault(x => x.Id == id) is { } existing) return existing.Id;
            if (pending != null && File.Exists(Path.Combine(Folder(id), "session.json"))) return null;
            sessions.Add(new Session
            {
                Id = id,
                Title = title,
                Renamed = true,
                StartedAt = startedAt.ToUniversalTime(),
                EndedAt = startedAt.ToUniversalTime().AddSeconds(Math.Max(1, durationSeconds)),
                RecordedSeconds = durationSeconds,
            });
            sessions.Sort((a, b) => b.StartedAt.CompareTo(a.StartedAt));
        }
        SaveNow(id);
        Changed?.Invoke();
        return id;
    }
}
