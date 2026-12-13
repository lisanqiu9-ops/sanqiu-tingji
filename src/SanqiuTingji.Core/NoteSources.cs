using System.Security.Cryptography;
using System.Text;

namespace SanqiuTingji;

public enum NoteSourceStatus { Unknown, Current, Stale }

/// One render's source checks. Reuse across versions, not across edits.
public sealed class NoteSourceCheck(Session session)
{
    private string? fingerprint, legacyHash;
    private Dictionary<string, UserNote?>? byId;

    internal string SessionId => session.Id;
    internal string Fingerprint => fingerprint ??= ComputeFingerprint(session);
    internal string LegacyHash => legacyHash ??= SessionStore.ComputeSourceHash(session.Lines, session.UserNotes);

    internal UserNote? Find(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        if (byId == null)
        {
            byId = new(StringComparer.Ordinal);
            foreach (var n in session.UserNotes ?? [])
                if (!string.IsNullOrWhiteSpace(n.Id) && !byId.TryAdd(n.Id, n)) byId[n.Id] = null;
        }
        return byId.GetValueOrDefault(id);
    }

    // The v1 text-only digest remains readable by older builds. Use a separate,
    // length-delimited digest for exact times, identities and speaker attribution.
    // Ignore translation, glossary audit data and other fields not fed to notes.
    internal static string ComputeFingerprint(Session s)
    {
        using var sha = SHA256.Create();
        using var stream = new CryptoStream(Stream.Null, sha, CryptoStreamMode.Write);
        using var buffer = new BufferedStream(stream, 16384);
        using var writer = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true);
        writer.Write(s.StartedAt.ToUniversalTime().Ticks / TimeSpan.TicksPerSecond);
        writer.Write(s.Lines.Count);
        foreach (var line in s.Lines)
        {
            writer.Write(line.Id ?? "");
            writer.Write(line.T);
            writer.Write(line.Src ?? "");
            writer.Write(line.Speaker ?? "");
            writer.Write(line.Voice.HasValue);
            if (line.Voice is { } voice) writer.Write(voice);
        }
        var names = SpeakerLabels.Names(s);
        writer.Write(names.Count);
        foreach (var (number, name) in names.OrderBy(p => p.Key))
        {
            writer.Write(number);
            writer.Write(name);
        }
        writer.Write(s.UserNotes?.Count ?? 0);
        foreach (var note in s.UserNotes ?? [])
        {
            writer.Write(note.Id ?? "");
            writer.Write(note.T.HasValue);
            if (note.T is { } t) writer.Write(t);
            writer.Write(note.Text ?? "");
        }
        writer.Flush();
        stream.FlushFinalBlock();
        return Convert.ToHexString(sha.Hash!);
    }
}

/// In-memory evidence coordinates from the input, never the reply-time meeting.
/// No prompt text, transcript or user note text is retained here.
internal sealed class NoteGenerationSource
{
    internal string SessionId { get; }
    internal string Fingerprint { get; }
    internal string LegacyHash { get; }
    internal double[] LineTimes { get; }
    internal double?[] NoteTimes { get; }
    private readonly string?[] ids;
    internal bool[] Included { get; }

    internal NoteGenerationSource(Session session)
    {
        var source = new NoteSourceCheck(session);
        SessionId = session.Id;
        Fingerprint = source.Fingerprint;
        LegacyHash = source.LegacyHash;
        LineTimes = session.Lines.Select(l => l.T).ToArray();
        NoteTimes = session.UserNotes?.Select(n => n.T).ToArray() ?? [];
        ids = session.UserNotes?.Select(n => source.Find(n.Id)?.Id).ToArray() ?? [];
        Included = new bool[ids.Length];
    }

    // Map workers can overlap; writes are idempotent and read after WhenAll.
    internal void Include(int number) => Included[number - 1] = true;
    internal void Reset() => Array.Clear(Included);
    internal int? Count
    {
        get
        {
            var count = Included.Count(used => used);
            return count > 0 ? count : null;
        }
    }
    internal List<string?> Map() => ids.Select((id, i) => Included[i] ? id : null).ToList();
}
