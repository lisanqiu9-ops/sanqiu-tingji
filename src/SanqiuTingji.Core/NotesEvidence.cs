using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SanqiuTingji;

internal sealed record NotesExtract(int Line, int Offset, string Quote, string? Section = null, bool Fallback = false, bool Clipped = false);

internal static class NotesEvidence
{
    private const int QuoteLimit = 320, CountLimit = 18;
    private static readonly JsonSerializerOptions Wire = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    internal static string Encode(List<NotesExtract> items) => JsonSerializer.Serialize(new { extracts = items.Select(e => new
        { id = $"L{e.Line + 1}", quote = e.Quote, section = e.Section }) }, Wire);

    private static string? String(JsonElement o, string key) => o.TryGetProperty(key, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
    private static bool Stop(char c) => c is '。' or '！' or '？' or '!' or '?' or '\r' or '\n';
    // In particular, do not treat the dot in a version number, decimal, abbreviation or URL as
    // a safe boundary for cutting context. Short English utterances can always be quoted whole.
    private static bool StartsSentence(string s, int i)
    {
        while (i > 0 && char.IsWhiteSpace(s[i - 1])) { if (Stop(s[--i])) return true; }
        return i == 0 || Stop(s[i - 1]);
    }
    private static bool EndsSentence(string s, int end)
    {
        if (Stop(s[end - 1])) return true;
        while (end < s.Length && char.IsWhiteSpace(s[end])) { if (Stop(s[end++])) return true; }
        return end == s.Length;
    }
    private static string? Section(string? requested, string quote, NoteTemplate template)
    {
        var part = template.Sections.FirstOrDefault(p => p.Key == requested);
        if (part == null) return null;
        // A model cannot turn a neutral remark into an action/decision by putting it in a bucket.
        // Only transcribe a label actually present at the start of the complete source utterance.
        IEnumerable<string> labels = part.Key switch
        {
            "conclusions" => [part.Title, "决议", "决定", "Decision", "Resolution"],
            "todos" => [part.Title, "待办", "行动项", "Action item", "To-do"],
            _ => [part.Title]
        };
        return labels.Any(label => label.Length > 0 && (quote.StartsWith(label + ":", StringComparison.OrdinalIgnoreCase) ||
            quote.StartsWith(label + "：", StringComparison.OrdinalIgnoreCase))) ? part.Key : null;
    }
    private static NotesExtract? Match(NotesBatch.Slice slice, string src, string quote, string? section, NoteTemplate template)
    {
        int stop = slice.Offset + slice.Length;
        for (int i = slice.Offset; i + quote.Length <= stop;)
        {
            var pos = src.IndexOf(quote, i, stop - i, StringComparison.Ordinal);
            if (pos < 0) break;
            if (StartsSentence(src, pos) && EndsSentence(src, pos + quote.Length))
            {
                bool entire = slice.Length == src.Length && src.AsSpan().Trim().SequenceEqual(quote);
                // Retain the surrounding short turn, including neighbouring corrections/qualifiers.
                if (!entire && slice.Length == src.Length && src.Length <= QuoteLimit)
                    return new(slice.Line, 0, src.Trim());
                return new(slice.Line, pos, quote, entire ? Section(section, quote, template) : null);
            }
            i = pos + quote.Length;
        }
        return null;
    }
    internal static List<NotesExtract>? Select(string raw, List<NotesBatch.Slice>? slices, List<NotesExtract>? children, int split,
        IReadOnlyList<TranscriptLine> lines, NoteTemplate template, string language, CancellationToken ct)
    {
        var a = raw.IndexOf('{'); var b = raw.LastIndexOf('}');
        if (a < 0 || b <= a) return null;
        try
        {
            using var doc = JsonDocument.Parse(raw.AsMemory(a, b - a + 1));
            var obj = doc.RootElement;
            if (obj.ValueKind != JsonValueKind.Object) return null;
            var selected = new List<NotesExtract>();
            if (obj.TryGetProperty("extracts", out var extracts) && extracts.ValueKind == JsonValueKind.Array)
            {
                var byLine = slices?.ToDictionary(x => x.Line);
                foreach (var e in extracts.EnumerateArray())
                {
                    ct.ThrowIfCancellationRequested();
                    if (e.ValueKind != JsonValueKind.Object || String(e, "id") is not { Length: >= 2 and <= 11 } id || id[0] != 'L' ||
                        !int.TryParse(id.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out int n) || n < 1 || n > lines.Count ||
                        id != "L" + n.ToString(CultureInfo.InvariantCulture) || String(e, "quote") is not { Length: > 0 and <= QuoteLimit } quote ||
                        string.IsNullOrWhiteSpace(quote)) continue;
                    NotesExtract? found = null;
                    if (children != null) found = children.FirstOrDefault(x => x.Line == n - 1 && x.Quote == quote);
                    else if (byLine!.TryGetValue(n - 1, out var slice)) found = Match(slice, lines[n - 1].Src, quote, String(e, "section"), template);
                    if (found != null) selected.Add(found);
                    if (selected.Count == 2 * CountLimit) break;
                }
            }
            else
            {
                // Older providers sometimes ignore the extraction schema and return prose JSON.
                // Recognise this for compatibility but never let their prose reach the reducer or storage.
                var legacy = String(obj, "summary");
                if (string.IsNullOrWhiteSpace(legacy) || !NotesPrompt.Written(new() { Summary = legacy }, language)) return null;
            }
            if (selected.Count == 0)
            {
                if (children != null) selected.AddRange(children.Select(c => c with { Fallback = true }));
                else selected.AddRange(Sample(slices!, lines, ct));
            }
            else if (children != null && split > 0 && split < children.Count)
            {
                // Filtering is allowed, silently losing an entire chronological half is not.
                foreach (var half in new[] { children.GetRange(0, split), children.GetRange(split, children.Count - split) })
                    if (!half.Any(c => selected.Any(s => s.Line == c.Line && s.Quote == c.Quote)))
                        selected.Add(half[half.Count / 2] with { Fallback = true });
            }
            // Even if the root selected only strong excerpts, tell the reader when part of the
            // material it received came from automatic sampling rather than verified model choices.
            if (selected.Any(x => x.Fallback) || children?.Any(x => x.Fallback) == true) selected = selected.Select(x => x with { Fallback = true }).ToList();
            return Bound(selected);
        }
        catch (JsonException) { return null; }
    }

    private static IEnumerable<NotesExtract> Sample(List<NotesBatch.Slice> slices, IReadOnlyList<TranscriptLine> lines, CancellationToken ct)
    {
        // One informative turn per chronological band. Do not split a clause and present the
        // result as a decision. Unpunctuated overlong turns can only appear as marked fragments.
        for (int band = 0, bands = Math.Min(6, slices.Count); band < bands; band++)
        {
            NotesExtract? best = null;
            int bestScore = -1;
            for (int i = band * slices.Count / bands; i < (band + 1) * slices.Count / bands; i++)
            {
                ct.ThrowIfCancellationRequested();
                var s = slices[i]; var src = lines[s.Line].Src;
                var span = src.AsSpan(s.Offset, s.Length).TrimStart();
                int offset = s.Offset + s.Length - span.Length;
                int take = Math.Min(QuoteLimit, span.Length);
                bool clipped = s.Length != src.Length || span.Length > QuoteLimit;
                if (take > 0 && char.IsHighSurrogate(span[take - 1])) take--;
                if (clipped && take > 0)
                {
                    for (int j = 0; j < take; j++) if (Stop(span[j])) { take = j + 1; clipped = !StartsSentence(src, offset); break; }
                }
                var quote = span[..take].TrimEnd().ToString();
                if (quote.Length == 0) continue;
                int score = Math.Min(quote.Length, 90) + (clipped ? 0 : 100);
                if (score > bestScore) { bestScore = score; best = new(s.Line, offset, quote, Fallback: true, Clipped: clipped); }
            }
            if (best != null) yield return best;
        }
    }

    private static List<NotesExtract> Bound(List<NotesExtract> selected)
    {
        // Ignore serial numbering on otherwise identical, explicitly numbered transcript labels.
        // Never strip numbers from facts in the body (price, dates, versions, measurements).
        var unique = selected.OrderBy(x => x.Line).ThenBy(x => x.Offset)
            .DistinctBy(x => Regex.Replace(x.Quote, @"^(合成讨论|发言片段|Transcript segment)\s*[0-9]+\s*[:：]", "$1: ", RegexOptions.CultureInvariant)).ToList();
        int count = Math.Min(CountLimit, unique.Count);
        while (count > 0)
        {
            var keep = Enumerable.Range(0, count).Select(i => unique[count == 1 ? 0 : i * (unique.Count - 1) / (count - 1)]).ToList();
            if (Encode(keep).Length <= 6000) return keep;
            count--;
        }
        return [];
    }

    internal static MeetingNotes Render(List<NotesExtract> selected, IReadOnlyList<TranscriptLine> lines, NoteTemplate template, string language)
    {
        if (selected.Count == 0) throw new AiException(AiFailure.Parse);
        var (title, auto) = language switch
        {
            "Simplified Chinese" or "Cantonese" => ("原文摘录", "原文摘录（含自动选取的片段）"),
            "Traditional Chinese" => ("原文摘錄", "原文摘錄（含自動選取的片段）"),
            "Japanese" => ("原文の抜粋", "原文の抜粋（自動選択を含む）"), "Korean" => ("원문 발췌", "원문 발췌 (자동 선택 포함)"),
            "French" => ("Extraits originaux", "Extraits originaux (dont une sélection automatique)"),
            "Spanish" => ("Extractos originales", "Extractos originales (incluye selección automática)"),
            "German" => ("Originalzitate", "Originalzitate (teils automatisch ausgewählt)"),
            "Portuguese" => ("Excertos originais", "Excertos originais (inclui seleção automática)"),
            _ => ("Source excerpts", "Source excerpts (includes automatic selections)")
        };
        static string Display(NotesExtract e) => $"[L{e.Line + 1}] “{(e.Clipped ? "…" : "")}{e.Quote}{(e.Clipped ? "…" : "")}”";
        int n = Math.Min(5, selected.Count);
        var overview = Enumerable.Range(0, n).Select(i => selected[n == 1 ? 0 : i * (selected.Count - 1) / (n - 1)]).ToList();
        var notes = new MeetingNotes { TemplateId = template.Id, Title = selected.Any(x => x.Fallback) ? auto : title,
            Summary = string.Join("\n", overview.Select(Display)), SourceExcerpts = selected.Select(x => new NoteExcerpt(x.Line + 1, x.Quote)).ToList(),
            Sections = template.Sections.Select(s => new NoteSection { Key = s.Key, Title = s.Title, Style = s.Style,
                Items = selected.Where(x => x.Section == s.Key).Select(x => new NoteItem { Text = $"[L{x.Line + 1}] “{x.Quote}”", Support = 1, T = lines[x.Line].T }).ToList() }).ToList() };
        notes.Conclusions = notes.Sections.FirstOrDefault(s => s.Key == "conclusions")?.Items ?? [];
        notes.Todos = notes.Sections.FirstOrDefault(s => s.Key == "todos")?.Items ?? [];
        if (template.Topics)
        {
            foreach (var group in selected.Where(x => x.Section == null && !overview.Contains(x)).Chunk(4))
                notes.Topics.Add(new() { Start = lines[group[0].Line].T, Title = title + " · " + TranscriptExport.Clock(lines[group[0].Line].T),
                    Points = group.Select(Display).ToList(), PointTimes = group.Select(x => (double?)lines[x.Line].T).ToList() });
        }
        else notes.Summary = string.Join("\n", selected.Where(x => x.Section == null || overview.Contains(x)).Select(Display));
        // Some readers render the overview but not the meeting title. Keep provenance visible there too.
        notes.Summary = notes.Title + "\n" + notes.Summary;
        return notes;
    }
}
