using System.Text.Json;

namespace SanqiuTingji;

/// One learned or externally proposed glossary correction waiting for user review.
public sealed class GlossarySuggestion
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];
    /// Misheard text observed before user edit / polish (empty allowed for MCP new-term proposals).
    public string Before { get; set; } = "";
    /// Preferred correct spelling.
    public string After { get; set; } = "";
    /// "manual", "polish", or "mcp".
    public string Source { get; set; } = "manual";
    public string Note { get; set; } = "";
    public string Group { get; set; } = "";
    public int EvidenceCount { get; set; } = 1;
    public bool Dismissed { get; set; }
    public DateTime FirstSeenUtc { get; set; } = DateTime.UtcNow;
    public DateTime LastSeenUtc { get; set; } = DateTime.UtcNow;

    public GlossarySuggestion Clone() => new()
    {
        Id = Id, Before = Before, After = After, Source = Source, Note = Note, Group = Group,
        EvidenceCount = EvidenceCount, Dismissed = Dismissed, FirstSeenUtc = FirstSeenUtc, LastSeenUtc = LastSeenUtc,
    };
}

/// Proposal payload written by external tools (such as `SanqiuTingji.Mcp`) into `glossary-proposals.json`.
/// Proposals never modify `glossary.json` directly; the user confirms them inside the desktop app.
public sealed class GlossaryProposalBatch
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string Source { get; set; } = "mcp";
    public string Summary { get; set; } = "";
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public List<GlossaryProposalItem> Items { get; set; } = [];
}

public sealed class GlossaryProposalItem
{
    public string Before { get; set; } = "";
    public string After { get; set; } = "";
    public string Note { get; set; } = "";
    public string Group { get; set; } = "";
}

/// Learns recurring lexical corrections from manual fixes and accepted AI polish passes, and
/// surfaces both learned candidates and external MCP proposals for one-click user confirmation.
public sealed class GlossaryLearning
{
    public const int DefaultMinAutoEvidence = 2;
    private const int MaxCandidates = 200;
    private const int MaxDiffLineLength = 180;

    private readonly object gate = new();
    private readonly string candidatesPath;
    private readonly string proposalsPath;
    private List<GlossarySuggestion> candidates = [];

    public event Action? Changed;

    public GlossaryLearning(string? candidatesPath = null, string? proposalsPath = null)
    {
        this.candidatesPath = candidatesPath ?? Path.Combine(Paths.Roaming, "glossary-candidates.json");
        this.proposalsPath = proposalsPath ?? Path.Combine(Paths.Roaming, "glossary-proposals.json");
        Load();
    }

    public string CandidatesPath => candidatesPath;
    public string ProposalsPath => proposalsPath;

    /// Extracts concise lexical substitution pairs (`Before -> After`) between an original line
    /// and a corrected line. Filters out full-sentence rewrites and punctuation-only edits.
    public static List<(string Before, string After)> ExtractCorrections(string before, string after)
    {
        before = (before ?? "").Trim();
        after = (after ?? "").Trim();
        if (before.Length == 0 || after.Length == 0 || before == after) return [];
        if (before.Length > MaxDiffLineLength || after.Length > MaxDiffLineLength) return [];

        var a = before.ToCharArray();
        var b = after.ToCharArray();
        var n = a.Length;
        var m = b.Length;

        // Standard character-level LCS table (<= 180x180 => tiny & fast).
        var dp = new int[n + 1, m + 1];
        for (var i = n - 1; i >= 0; i--)
        {
            for (var j = m - 1; j >= 0; j--)
                dp[i, j] = a[i] == b[j] ? dp[i + 1, j + 1] + 1 : Math.Max(dp[i + 1, j], dp[i, j + 1]);
        }

        // Walk LCS to collect contiguous substitution hunks.
        var hunks = new List<(string Old, string New)>();
        var x = 0;
        var y = 0;
        var equalCount = 0;
        var oldBuf = new System.Text.StringBuilder();
        var newBuf = new System.Text.StringBuilder();

        void Flush()
        {
            if (oldBuf.Length == 0 && newBuf.Length == 0) return;
            hunks.Add((oldBuf.ToString().Trim(), newBuf.ToString().Trim()));
            oldBuf.Clear();
            newBuf.Clear();
        }

        while (x < n && y < m)
        {
            if (a[x] == b[y])
            {
                Flush();
                equalCount++;
                x++;
                y++;
            }
            else if (dp[x + 1, y] >= dp[x, y + 1])
            {
                oldBuf.Append(a[x++]);
            }
            else
            {
                newBuf.Append(b[y++]);
            }
        }
        while (x < n) oldBuf.Append(a[x++]);
        while (y < m) newBuf.Append(b[y++]);
        Flush();

        if (hunks.Count == 0 || hunks.Count > 3) return [];
        var maxLen = Math.Max(n, m);
        var editRatio = 1.0 - (equalCount / (double)maxLen);
        if (editRatio > 0.38) return [];

        var results = new List<(string Before, string After)>();
        foreach (var (oldText, newText) in hunks)
        {
            if (oldText.Length < 2 || newText.Length < 2) continue;
            if (oldText.Length > 14 || newText.Length > 18) continue;
            if (oldText == newText) continue;
            if (!HasWordChars(oldText) || !HasWordChars(newText)) continue;
            // Skip changes that only tweak punctuation/spaces while leaving the letters identical.
            if (LettersOnly(oldText) == LettersOnly(newText)) continue;
            if (!results.Contains((oldText, newText))) results.Add((oldText, newText));
        }
        return results;
    }

    /// Records an explicit user word replacement (e.g. from `CorrectMeeting`), immediately eligible
    /// for confirmation on the glossary screen.
    public int RecordExplicit(string before, string after, string source = "manual", string note = "", string group = "")
    {
        before = (before ?? "").Trim();
        after = (after ?? "").Trim();
        if (after.Length == 0 || before == after) return 0;
        if (before.Length > 24 || after.Length > 32) return 0;
        return RecordPair(before, after, source, weight: DefaultMinAutoEvidence, note, group) ? 1 : 0;
    }

    /// Extracts lexical diffs from a before/after line edit and accumulates evidence counts.
    public int RecordDiff(string before, string after, string source = "polish")
    {
        var pairs = ExtractCorrections(before, after);
        var added = 0;
        foreach (var (oldText, newText) in pairs)
        {
            if (RecordPair(oldText, newText, source, weight: 1, "", "")) added++;
        }
        return added;
    }

    /// Imports any pending external proposal batches from `glossary-proposals.json` into the review queue.
    public int IngestExternalProposals()
    {
        if (!File.Exists(proposalsPath)) return 0;
        List<GlossaryProposalBatch>? batches;
        try
        {
            var json = File.ReadAllText(proposalsPath);
            batches = JsonSerializer.Deserialize<List<GlossaryProposalBatch>>(json, Json.Options);
        }
        catch (Exception e)
        {
            Log.Debug($"glossary-learning: failed to read proposals {e.GetType().Name}");
            return 0;
        }
        if (batches == null || batches.Count == 0) return 0;

        var count = 0;
        foreach (var batch in batches)
        {
            var src = string.IsNullOrWhiteSpace(batch.Source) ? "mcp" : batch.Source.Trim();
            foreach (var item in batch.Items)
            {
                var after = (item.After ?? "").Trim();
                var before = (item.Before ?? "").Trim();
                if (after.Length == 0 || after.Length > 48 || before.Length > 48 || before == after) continue;
                var note = !string.IsNullOrWhiteSpace(item.Note) ? item.Note.Trim() : batch.Summary.Trim();
                if (RecordPair(before, after, src, weight: DefaultMinAutoEvidence, note, (item.Group ?? "").Trim()))
                    count++;
            }
        }
        try { File.Delete(proposalsPath); } catch { }
        return count;
    }

    /// Appends a proposal batch atomically into `glossary-proposals.json` (used by `SanqiuTingji.Mcp`).
    public static void AppendProposalBatch(string proposalsFile, GlossaryProposalBatch batch)
    {
        var existing = new List<GlossaryProposalBatch>();
        try
        {
            if (File.Exists(proposalsFile))
                existing = JsonSerializer.Deserialize<List<GlossaryProposalBatch>>(File.ReadAllText(proposalsFile), Json.Options) ?? [];
        }
        catch { }

        existing.Add(batch);
        if (existing.Count > 20) existing.RemoveRange(0, existing.Count - 20);
        var dir = Path.GetDirectoryName(proposalsFile);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tmp = proposalsFile + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(existing, Json.Options));
        File.Move(tmp, proposalsFile, overwrite: true);
    }

    /// Returns review-ready suggestions (ingesting any new external proposals first) that are not
    /// dismissed and not already covered by the user's glossary.
    public IReadOnlyList<GlossarySuggestion> PendingSuggestions(Glossary glossary, int minAutoEvidence = DefaultMinAutoEvidence)
    {
        IngestExternalProposals();
        var terms = glossary.Terms;
        lock (gate)
        {
            return candidates
                .Where(c => !c.Dismissed
                            && (c.Source == "mcp" || c.EvidenceCount >= minAutoEvidence)
                            && !IsAlreadyCovered(c, terms))
                .OrderByDescending(c => c.Source == "mcp")
                .ThenByDescending(c => c.EvidenceCount)
                .ThenByDescending(c => c.LastSeenUtc)
                .Select(c => c.Clone())
                .ToList();
        }
    }

    /// Returns all non-dismissed candidates (for read-only inspection via MCP).
    public IReadOnlyList<GlossarySuggestion> AllActiveCandidates()
    {
        lock (gate)
            return candidates.Where(c => !c.Dismissed)
                .OrderByDescending(c => c.EvidenceCount)
                .ThenByDescending(c => c.LastSeenUtc)
                .Select(c => c.Clone())
                .ToList();
    }

    /// Applies one suggestion into the user's glossary (merging into an existing term if `After`
    /// already exists) and removes it from the candidate queue.
    public bool Accept(string id, Glossary glossary)
    {
        GlossarySuggestion? item;
        lock (gate)
        {
            item = candidates.FirstOrDefault(c => c.Id == id)?.Clone();
            if (item == null) return false;
        }

        var existing = glossary.FindByText(item.After);
        if (existing != null)
        {
            if (item.Before.Length > 0 && !existing.Misheard.Contains(item.Before, StringComparer.OrdinalIgnoreCase))
                existing.Misheard.Add(item.Before);
            if (string.IsNullOrWhiteSpace(existing.Note) && !string.IsNullOrWhiteSpace(item.Note))
                existing.Note = item.Note;
            if (string.IsNullOrWhiteSpace(existing.Group) && !string.IsNullOrWhiteSpace(item.Group))
                existing.Group = item.Group;
            existing.Enabled = true;
            glossary.Save(existing);
        }
        else
        {
            var term = new GlossaryTerm
            {
                Text = item.After,
                Misheard = item.Before.Length > 0 ? [item.Before] : [],
                Note = item.Note,
                Group = item.Group,
                Enabled = true,
            };
            glossary.Save(term);
        }

        lock (gate)
        {
            candidates.RemoveAll(c => c.Id == id);
            CommitLocked();
        }
        Changed?.Invoke();
        return true;
    }

    /// Dismisses one suggestion permanently so the same pair is not suggested again.
    public bool Dismiss(string id)
    {
        var changed = false;
        lock (gate)
        {
            var item = candidates.FirstOrDefault(c => c.Id == id);
            if (item != null && !item.Dismissed)
            {
                item.Dismissed = true;
                item.LastSeenUtc = DateTime.UtcNow;
                CommitLocked();
                changed = true;
            }
        }
        if (changed) Changed?.Invoke();
        return changed;
    }

    private bool RecordPair(string before, string after, string source, int weight, string note, string group)
    {
        var changed = false;
        lock (gate)
        {
            var existing = candidates.FirstOrDefault(c =>
                string.Equals(c.Before, before, StringComparison.OrdinalIgnoreCase)
                && string.Equals(c.After, after, StringComparison.OrdinalIgnoreCase));
            if (existing != null)
            {
                if (existing.Dismissed && source != "mcp") return false;
                existing.Dismissed = false;
                existing.EvidenceCount += Math.Max(1, weight);
                existing.LastSeenUtc = DateTime.UtcNow;
                if (source == "mcp") existing.Source = "mcp";
                if (string.IsNullOrWhiteSpace(existing.Note) && !string.IsNullOrWhiteSpace(note)) existing.Note = note;
                if (string.IsNullOrWhiteSpace(existing.Group) && !string.IsNullOrWhiteSpace(group)) existing.Group = group;
                changed = true;
            }
            else
            {
                candidates.Add(new GlossarySuggestion
                {
                    Before = before,
                    After = after,
                    Source = source,
                    Note = note,
                    Group = group,
                    EvidenceCount = Math.Max(1, weight),
                    FirstSeenUtc = DateTime.UtcNow,
                    LastSeenUtc = DateTime.UtcNow,
                });
                if (candidates.Count > MaxCandidates)
                {
                    var drop = candidates
                        .OrderBy(c => c.Dismissed ? 0 : 1)
                        .ThenBy(c => c.EvidenceCount)
                        .ThenBy(c => c.LastSeenUtc)
                        .First();
                    candidates.Remove(drop);
                }
                changed = true;
            }
            if (changed) CommitLocked();
        }
        if (changed) Changed?.Invoke();
        return changed;
    }

    private static bool IsAlreadyCovered(GlossarySuggestion s, IReadOnlyList<GlossaryTerm> terms)
    {
        var match = terms.FirstOrDefault(t => string.Equals(t.Text, s.After, StringComparison.OrdinalIgnoreCase));
        if (match == null) return false;
        if (s.Before.Length == 0) return true;
        return match.Misheard.Any(m => string.Equals(m, s.Before, StringComparison.OrdinalIgnoreCase));
    }

    private static bool HasWordChars(string s) => s.Any(char.IsLetterOrDigit);

    private static string LettersOnly(string s) =>
        new([.. s.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant)]);

    private void Load()
    {
        try
        {
            if (File.Exists(candidatesPath))
                candidates = JsonSerializer.Deserialize<List<GlossarySuggestion>>(File.ReadAllText(candidatesPath), Json.Options) ?? [];
        }
        catch
        {
            candidates = [];
        }
    }

    private void CommitLocked()
    {
        try
        {
            var dir = Path.GetDirectoryName(candidatesPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var tmp = candidatesPath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(candidates, Json.Options));
            File.Move(tmp, candidatesPath, overwrite: true);
        }
        catch (Exception e)
        {
            Log.Debug($"glossary-learning: save failed {e.GetType().Name}");
        }
    }
}
