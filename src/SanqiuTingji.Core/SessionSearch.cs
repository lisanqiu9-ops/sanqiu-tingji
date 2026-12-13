namespace SanqiuTingji;

/// Searches displayed content, including legacy notes and custom template sections.
public static class SessionSearch
{
    public static bool Matches(Session session, string query) => Matches(session, query, default);

    public static bool Matches(Session session, string query, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        query = query.Trim();
        if (query.Length == 0) return true;
        // A query consisting only of Han characters, spaces and digits has no case pairs.
        // Use the vectorized ordinal search in that common case, including in mixed text.
        var comparison = query.All(c => c is >= '\u4e00' and <= '\u9fff' or >= '0' and <= '9' or ' ')
            ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        bool Contains(string? text) => text?.Contains(query, comparison) == true;
        if (Contains(session.DisplayTitle) || (session.UserNotes?.Any(n => Contains(n.Text)) == true)) return true;
        for (var i = 0; i < session.Lines.Count; ++i)
        {
            if ((i & 255) == 0) ct.ThrowIfCancellationRequested();
            var line = session.Lines[i];
            if (Contains(line.Src) || Contains(line.Dst)) return true;
        }
        if (session.Notes is not { } written) return false;
        var notes = SpeakerLabels.WithNames(written, SpeakerLabels.Names(session));
        return Contains(notes.Title) || Contains(notes.Summary)
            || notes.Topics.Any(t => Contains(t.Title) || Contains(t.Summary) || t.Points.Any(Contains)
                || (t.Fishbone is { } f && (Contains(f.Question) || f.Branches.Any(b => Contains(b.Label) || Contains(b.Detail)))))
            || notes.Parts().Any(p => Contains(p.Title) || p.Items.Any(i => Contains(i.Text) || Contains(i.Owner) || Contains(i.Due)))
            || notes.Terms.Any(t => Contains(t.Name) || Contains(t.Note) || t.Heard.Any(Contains));
    }
}

public sealed partial class SessionStore
{
    /// Copy each collection under the writer's lock, but never hold it during a transcript
    /// scan. Line text is replaced atomically; a subsequent Changed refresh picks up edits.
    public HashSet<string> Search(IEnumerable<string> ids, string query, CancellationToken ct)
    {
        var matches = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in ids)
        {
            ct.ThrowIfCancellationRequested();
            Session? snapshot;
            lock (gate)
            {
                snapshot = SnapshotLocked(id);
                if (snapshot?.Notes is { } notes) snapshot.Notes = CloneNotes(notes);
            }
            if (snapshot != null && SessionSearch.Matches(snapshot, query, ct)) matches.Add(id);
        }
        return matches;
    }
}
