using System.Runtime.CompilerServices;

namespace SanqiuTingji;

public sealed partial class SessionStore
{
    // A token belongs to the actual meeting object, not its reusable folder id. Never keep
    // prompts, responses or review drafts in the store, even for the current generation.
    private readonly ConditionalWeakTable<Session, object> polishTokens = new();

    internal (Session Snapshot, TranscriptPolish.Generation Run)? BeginPolish(string id)
    {
        lock (gate)
        {
            var current = sessions.FirstOrDefault(s => s.Id == id);
            if (current == null) return null;
            var run = new TranscriptPolish.Generation(current.Lines);
            var snapshot = SnapshotLocked(id)!;
            // Freeze the lines under the same lock; generated notes are not a polish input.
            snapshot.Lines = current.Lines.Select(line => line.Clone()).ToList();
            snapshot.Notes = null;
            polishTokens.AddOrUpdate(current, run.Token);
            return (snapshot, run);
        }
    }

    internal bool IsCurrentPolish(string id, TranscriptPolish.Generation run, Func<Session, bool>? validate = null)
    {
        lock (gate)
            return sessions.FirstOrDefault(s => s.Id == id) is { } session
                && polishTokens.TryGetValue(session, out var token) && token == run.Token
                && (validate == null || validate(session));
    }

    // Validate the generation and all target lines in the same critical section as the edit.
    // An undo (no run) also invalidates outstanding replies, review items and retry handles.
    internal bool TryEditPolish(string id, TranscriptPolish.Generation? run, Func<Session, bool> edit)
    {
        lock (gate)
        {
            var current = sessions.FirstOrDefault(s => s.Id == id);
            if (current == null) return false;
            if (run == null) polishTokens.Remove(current);
            else if (!polishTokens.TryGetValue(current, out var token) || token != run.Token) return false;
            if (!edit(current)) return true;
            dirty[id] = ++nextRevision;
            ScheduleSaveLocked();
        }
        Changed?.Invoke();
        return true;
    }
}
