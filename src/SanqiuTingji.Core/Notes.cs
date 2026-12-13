using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SanqiuTingji;

/// Meeting notes kept with the session (session.json › notes). Written by the AI while the meeting
/// runs and rewritten once over the whole transcript when it ends, in the shape a template asks for.
/// `Conclusions` and `Todos` stay filled as well, so the record keeps Cicada's format.
public sealed class MeetingNotes
{
    public string? Title { get; set; }
    public string Summary { get; set; } = "";
    public List<NoteTopic> Topics { get; set; } = [];
    public List<NoteItem> Conclusions { get; set; } = [];
    public List<NoteItem> Todos { get; set; } = [];
    public List<NoteTerm> Terms { get; set; } = [];
    /// The template's parts in its order (decisions and to-dos included), as written.
    public List<NoteSection>? Sections { get; set; }
    public string? TemplateId { get; set; }
    public int Covered { get; set; }
    /// How many user notes were included when these notes were generated (absent when 0).
    public int? UsedUserNotes { get; set; }
    public DateTime? UpdatedAt { get; set; }
    public bool Final { get; set; }
    // Runtime-only: a historic session missing Final must not be mistaken for our temporary draft.
    [System.Text.Json.Serialization.JsonIgnore] internal bool IsLiveDraft { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsEmpty => Summary.Length == 0 && Topics.Count == 0 && (Sections?.All(s => s.Items.Count == 0) ?? true);

    /// The parts to show, in order: the template's, or decisions and to-dos for older notes.
    public List<NoteSection> Parts() => Sections is { Count: > 0 } s ? s :
    [
        new() { Key = "conclusions", Title = "已经定下的", Style = "check", Items = Conclusions },
        new() { Key = "todos", Title = "待办事项", Style = "todo", Items = Todos },
    ];
}

public sealed class NoteSection
{
    public string Key { get; set; } = "";
    public string Title { get; set; } = "";
    public string Style { get; set; } = "dot";
    public List<NoteItem> Items { get; set; } = [];
}

public sealed class NoteTopic
{
    public double Start { get; set; }
    public string Title { get; set; } = "";
    public string Summary { get; set; } = "";
    public List<string> Points { get; set; } = [];
    public Fishbone? Fishbone { get; set; }
    public List<double?>? PointTimes { get; set; }
    /// Optional 1-based user note indices (N#) supporting each point (absent when none).
    public List<List<int>?>? PointUserNoteRefs { get; set; }

    public double? PointTime(int i) => PointTimes != null && i < PointTimes.Count ? PointTimes[i] : null;
    public IReadOnlyList<int>? PointNoteRefs(int i) => PointUserNoteRefs != null && i < PointUserNoteRefs.Count ? PointUserNoteRefs[i] : null;
}

public sealed class Fishbone
{
    public string Question { get; set; } = "";
    public List<FishboneBranch> Branches { get; set; } = [];
}

public sealed class FishboneBranch
{
    public string Label { get; set; } = "";
    public string Detail { get; set; } = "";
    public double? T { get; set; }
    public int Support { get; set; }
}

public sealed class NoteItem
{
    public string Text { get; set; } = "";
    public string? Owner { get; set; }
    /// The deadline as a real date ("11月6日（周三）"), resolved from what was said against the meeting's date.
    public string? Due { get; set; }
    public int Support { get; set; }
    public double? T { get; set; }
    /// 1-based user note indices (N#) cited as evidence for this item (absent when none).
    public List<int>? UserNoteRefs { get; set; }
}

public sealed class NoteTerm
{
    public string Name { get; set; } = "";
    public string Note { get; set; } = "";
    public List<string> Heard { get; set; } = [];

    /// Corrected spellings first: what a reader can't work out alone.
    public static List<NoteTerm> Ordered(IEnumerable<NoteTerm> terms)
    {
        var list = terms.ToList();
        return list.Where(t => t.Heard.Count > 0).Concat(list.Where(t => t.Heard.Count == 0)).ToList();
    }
}

/// The notes prompt (shaped by a template) and the lenient parser. The approach (content in the
/// system message, evidence ids checked against the transcript, one topic at a time) follows
/// Cicada's Notes.swift.
public static class NotesPrompt
{
    private static readonly string[] Weekdays = ["周日", "周一", "周二", "周三", "周四", "周五", "周六"];

    /// "2026年11月4日（周三）14:05", the meeting's start as the AI should date things from.
    public static string When(DateTime localStart) =>
        $"{localStart:yyyy年M月d日}（{Weekdays[(int)localStart.DayOfWeek]}）{localStart:HH:mm}";

    /// A moment of the meeting as a real clock time: the start plus seconds in ("14:05").
    public static string ClockAt(DateTime localStart, double seconds) =>
        localStart.AddSeconds(seconds).ToString("HH:mm", CultureInfo.InvariantCulture);

    /// Formats user notes with stable 1-based N# ids (preserving original ids when sliced for long-meeting chunks).
    public static string FormatUserNotes(IReadOnlyList<UserNote>? userNotes, IEnumerable<int>? oneBasedIndices = null,
        int maxChars = int.MaxValue, Action<int>? onUserNote = null)
    {
        if (userNotes == null || userNotes.Count == 0 || maxChars <= 0) return "";
        var sb = new StringBuilder();
        var indices = oneBasedIndices?.Where(idx => idx >= 1 && idx <= userNotes.Count).Distinct().Order()
            ?? Enumerable.Range(1, userNotes.Count);
        foreach (var num in indices)
        {
            var note = userNotes[num - 1];
            var text = (note.Text ?? "").Trim();
            if (text.Length == 0) continue;
            var normalized = text.Replace("\r\n", "\n").Replace("\r", "\n").Replace("\n", "\n  ");
            var stamp = note.T is { } sec ? TranscriptExport.Clock(sec) : "补充";
            var entry = $"[N{num} {stamp}] {normalized}";
            if (sb.Length > 0 && sb.Length + 1 + entry.Length > maxChars) break;
            if (sb.Length == 0 && entry.Length > maxChars)
            {
                if (maxChars > 16)
                {
                    var cut = maxChars - 1;
                    if (char.IsHighSurrogate(entry[cut - 1])) cut--;
                    sb.Append(entry.AsSpan(0, cut)).Append('…');
                    if (cut > entry.Length - normalized.Length) onUserNote?.Invoke(num);
                }
                break;
            }
            if (sb.Length > 0) sb.Append('\n');
            sb.Append(entry);
            onUserNote?.Invoke(num);
        }
        return sb.ToString();
    }

    public static string Build(MeetingNotes notes, IReadOnlyList<TranscriptLine> lines, int from, string language, bool final,
        IReadOnlyDictionary<int, string>? names = null, NoteTemplate? template = null, DateTime? meetingStart = null, string? transcript = null,
        IReadOnlyDictionary<string, int>? numbers = null, CancellationToken ct = default,
        IReadOnlyList<UserNote>? userNotes = null, string? userNotesOverride = null, Action<int>? onUserNote = null)
    {
        template ??= NoteTemplates.BuiltIn[0];
        var start = (meetingStart ?? DateTime.Now).ToLocalTime();
        numbers ??= SpeakerLabels.Numbers(lines);
        names ??= new Dictionary<int, string>();
        string Line(int i)
        {
            ct.ThrowIfCancellationRequested();
            var l = lines[i];
            // A named voice goes as its name: notes then say "George" rather than 发言人2.
            var who = l.Speaker == "me" ? "你"
                : numbers.TryGetValue(l.Id, out var n) ? (names.TryGetValue(n, out var nm) ? nm : $"发言人{n}")
                : numbers.Count == 0 ? "对方" : "未识别";
            return $"[L{i + 1} {TranscriptExport.Clock(l.T)} {who}] {l.Src}";
        }
        var current = "{}";
        if (!notes.IsEmpty)
        {
            var compact = new JsonObject
            {
                ["title"] = notes.Title,
                ["summary"] = notes.Summary,
            };
            if (template.Topics)
                compact["topics"] = JsonSerializer.SerializeToNode(notes.Topics.Select(t => new { start = t.Start, title = t.Title, summary = t.Summary, points = t.Points, fishbone = t.Fishbone }), Json.Options);
            foreach (var part in notes.Parts())
                compact[part.Key] = JsonSerializer.SerializeToNode(part.Items.Select(i => new { text = i.Text, owner = i.Owner, due = i.Due }), Json.Options);
            if (template.Terms) compact["terms"] = JsonSerializer.SerializeToNode(notes.Terms, Json.Options);
            current = compact.ToJsonString(Json.Options);
        }
        var formattedUserNotes = userNotesOverride ?? FormatUserNotes(userNotes, onUserNote: onUserNote);
        var hasUserNotes = !string.IsNullOrWhiteSpace(formattedUserNotes);
        var context = Math.Max(0, from - 2);
        var p = new StringBuilder();
        p.Append($"You keep notes for a meeting {(final ? "that has just ended. Rewrite them from the whole transcript" : "that is still going on. Update them with the new lines")}.\n");
        p.Append($"The meeting started {When(start)} (local time). Notes template: {template.Name}.\n");
        p.Append($"Write the notes in {language}. Return JSON only.\n\n");
        if (!final) p.Append($"Current notes (JSON):\n{current}\n\n");
        if (context < from)
            p.Append("Already covered (context only):\n" + string.Join("\n", Enumerable.Range(context, from - context).Select(Line)) + "\n\n");
        if (transcript != null || lines.Count > 0)
        {
            p.Append($"{(final ? "Transcript" : "New lines")} (id, mm:ss since the start, speaker 对方=the other side / 你=me / a name or 发言人N=one person on the other side, told apart by voice and possibly wrong / 未识别=someone on the other side not identified, text). Speech recognition makes mistakes, often in names: correct them from context, and write a public figure's name as the news spells it.\n");
            p.Append(transcript ?? string.Join("\n", Enumerable.Range(from, lines.Count - from).Select(Line)));
        }
        else if (hasUserNotes)
        {
            p.Append("Transcript: (No speech transcript was recorded; synthesize the meeting notes directly from the user's own notes below.)");
        }
        if (hasUserNotes)
        {
            p.Append("\n\nUser's own notes (id N1..Nk, optional mm:ss since start or 补充=added after meeting; written directly by the user — treat as high-priority ground truth for key metrics, names, terms, conclusions, and corrections where speech recognition is garbled or missed screen/PPT content):\n");
            p.Append(formattedUserNotes);
        }
        if (template.Topics)
        {
            if (final && lines.Count > 0)
            {
                var span = lines[^1].T - lines[0].T;
                var most = Math.Max(1, Math.Min(8, (int)(span / 180) + 1));
                p.Append($"\n\nThis meeting ran {TranscriptExport.Clock(span)}: use at most {most} topic{(most == 1 ? "" : "s")}.");
            }
            else if (!final && notes.Topics.Count > 0 && lines.Count > 0 && lines[^1].T - notes.Topics[^1].Start < 120)
            {
                var c = notes.Topics[^1];
                p.Append($"\n\nThe current topic \"{c.Title}\" started at {TranscriptExport.Clock(c.Start)}, under 2 minutes ago: do not start a new topic in this update; add the new lines to it.");
            }
            else if (!final && notes.Topics.Count == 0)
            {
                p.Append("\n\nThese are the first lines: make one topic.");
            }
        }

        var owner = numbers.Count == 0 ? "\"对方\" or \"你\" or null"
            : "the person's label from the transcript (a name like \"George\", or \"发言人2\"), \"你\", or null when unclear";
        var due = "a real date resolved against the meeting date, like \"11月6日（周三）\" or \"11月30日前\", or null when no deadline was said";

        // The shape: title and summary, then the template's parts.
        p.Append("\n\nReturn the full notes as one JSON object with exactly these keys:\n");
        p.Append("{\"title\": \"the meeting's name: what it is about, a few words\",\n");
        var summaryRange = final
            ? (template.Topics ? "3-5 concrete sentences on context, discussion, and outcomes" : "4-6 concrete sentences on context, facts, and outcomes")
            : (template.Topics ? "2-3 sentences on the whole meeting so far" : "3-5 sentences on the whole meeting so far");
        p.Append($" \"summary\": \"{summaryRange}\",\n");
        if (template.Topics)
        {
            var fish = template.Fishbone
                ? ",\n             \"fishbone\": null or {\"question\": \"the problem or question\", \"branches\": [{\"label\": \"2-6 words\", \"detail\": \"one short line\", \"t\": seconds, \"evidence\": [\"L5\"]}]}"
                : "";
            p.Append(" \"topics\": [{\"start\": seconds, \"title\": \"short title\", \"summary\": \"one sentence\", \"points\": [{\"text\": \"key point\", \"evidence\": [\"L4\"]}], \"evidence\": [\"L3\"]" + fish + "}],\n");
        }
        foreach (var s in template.Sections)
        {
            var fields = "\"text\": \"...\"" + (s.Owner ? $", \"owner\": {owner}" : "") + (s.Due ? $", \"due\": {due}" : "") + ", \"evidence\": [\"L7\"]";
            p.Append($" \"{s.Key}\": [{{{fields}}}],\n");
        }
        if (template.Terms)
            p.Append(" \"terms\": [{\"name\": \"correct spelling\", \"note\": \"who or what, a few words\", \"heard\": [\"how it was misrecognised\"]}],\n");
        p.Length -= 2;
        p.Append("}\n");

        p.Append(final
            ? "Rules (final notes — concrete, thorough, high-signal; keep figures, names, reasons, and constraints, even for short chats):\n"
            : "Rules (be brief: these notes are read at a glance during the meeting):\n");
        if (template.Focus.Length > 0) p.Append($"- Focus: {template.Focus}\n");
        p.Append("- title: a name for the whole meeting, like a calendar entry (at most 12 Chinese characters or 6 words; no date, no quotes, not \"会议\" alone). Keep the current title unless the meeting's subject has clearly changed.\n");
        p.Append(final
            ? $"- summary: {(template.Topics ? "3-5" : "4-6")} specific, clear sentences covering context, core facts, and conclusions (shorter if the meeting is brief or repetitive); no vague filler, no invented facts, and never treat repetition as agreement or new work.\n"
            : $"- summary: at most {(template.Topics ? 3 : 5)} short sentences.\n");
        if (template.Topics)
        {
            p.Append($"- Topics in time order, at most 8 in total. A topic is a stretch of the meeting, usually 3-10 minutes, not a single remark: start a new one only when the subject clearly changes and the current topic started at least 2 minutes before the newest line{(final ? "" : "; add at most one new topic per update")}. Otherwise add to the current one, and merge small neighbouring topics. Keep earlier topics as they are unless new lines correct them. The last topic is the one being discussed now.\n");
            p.Append(final
                ? "- 3-6 substantive points per topic with concrete facts, figures, options, and reasons (fewer if the discussion was brief — never invent facts to pad). Merge repeated points, and distinguish proposals or open questions from confirmed decisions.\n"
                : "- At most 4 points per topic, each one short phrase. Merge rather than repeat.\n");
            if (template.Fishbone) p.Append("- Add a fishbone only to a topic that discusses causes, reasons or factors (3-5 branches); otherwise null.\n");
        }
        foreach (var s in template.Sections)
            p.Append($"- {s.Key} ({s.Title}): {s.Instruction}. At most {(final ? 12 : 8)} items, each one clear {(final ? "specific" : "short")} line; [] when nothing relevant was said.\n");
        if (template.Sections.Any(s => s.Owner))
            p.Append("- owner: require an explicit assignment in the source, not a speaker label or a request to confirm who is responsible; otherwise null.\n");
        p.Append($"- Dates: resolve a uniquely specified day relative to {start:yyyy年M月d日} (e.g. tomorrow). Preserve the original precision: 'next week' remains 'next week', not a particular day, time, or deadline. Do not turn a planned submission into a commitment to finish all prior work.\n");
        p.Append(hasUserNotes
            ? "- Every topic, point, branch and item needs evidence: transcript line ids (\"L#\") and/or user note ids (\"N#\"). Never invent facts absent from both the transcript and the user's notes.\n" +
              "- User notes priority & uncertainty: prioritize the user's own notes (N#) to correct misheard speech and retain missed metrics, owners, dates, or decisions, and make sure every substantive user note is covered in the appropriate section. Respect uncertainty: if a user note is phrased as a question, doubt, or reminder to check (e.g., starts with '?' / '？' or asks to verify), record it under open questions/risks/follow-ups rather than confirmed decisions.\n"
            : "- Every topic, point, branch and item needs evidence: the ids of the lines that say it. Never state anything the transcript does not say.\n");
        if (template.Terms)
            p.Append("- terms: at most 10 in total, replacing less useful ones rather than adding: first names the transcript misspells (heard), then the people, places and jargon a reader would not know. Leave out what everyone knows unless it was misheard. name is the correct spelling in the transcript's language; heard lists only the wrong forms the transcript used; note is a few words.\n");
        p.Append($"- Write the meeting title and every summary, title, point, branch and item in {language}, even when the transcript is in another language. Only term names keep the transcript's spelling.\n");
        p.Append("- Write about what was said, never about the transcript or recognition quality.\n");
        p.Append("- Use empty arrays when there is nothing. No markdown, no text outside the JSON; output compact minified JSON without extra indentation.");
        return p.ToString();
    }

    /// Whether the notes' own words are in `language`: Chinese, Japanese and Korean need a fair
    /// share of CJK, other languages must not be mostly CJK.
    public static bool Written(MeetingNotes notes, string language)
    {
        var text = notes.Summary + string.Concat(notes.Topics.Select(t => t.Title));
        if (text.Length < 8) text += string.Concat(notes.Parts().SelectMany(s => s.Items).Select(i => i.Text).Take(5));
        var (cjk, letters) = Languages.CjkShare(text);
        if (letters == 0) return true;
        var wantsCjk = new[] { "Chinese", "Japanese", "Korean" }.Any(language.Contains);
        return wantsCjk ? cjk * 5 >= letters : cjk * 2 < letters;
    }

    /// Lenient: missing keys become empty, evidence ids are checked against the transcript (L#) and user notes (N#).
    public static MeetingNotes? Parse(string raw, IReadOnlyList<double> times, double startedAt, NoteTemplate? template = null,
        IReadOnlyList<double?>? userNoteTimes = null, IReadOnlyList<bool>? includedUserNotes = null, bool unboundUserNotes = false)
    {
        template ??= NoteTemplates.BuiltIn[0];
        var a = raw.IndexOf('{');
        var b = raw.LastIndexOf('}');
        if (a < 0 || b <= a) return null;
        JsonObject? root;
        try { root = JsonNode.Parse(raw[a..(b + 1)]) as JsonObject; }
        catch { return null; }
        if (root == null) return null;

        static string Str(JsonNode? v) => v is JsonValue jv && jv.TryGetValue<string>(out var s) ? s.Trim() : "";
        static double? Num(JsonNode? v)
        {
            if (v is not JsonValue jv) return null;
            if (jv.TryGetValue<double>(out var d)) return d;
            if (jv.TryGetValue<string>(out var s) && double.TryParse(s, out d)) return d;
            return null;
        }
        (HashSet<int> Lines, HashSet<int> Notes) Evidence(JsonNode? v)
        {
            var lineSet = new HashSet<int>();
            var noteSet = new HashSet<int>();
            if (v is not JsonArray arr) return (lineSet, noteSet);
            foreach (var x in arr)
            {
                var id = Str(x);
                if (id.Length == 0) continue;
                var first = id[0];
                var isNote = first is 'N' or 'n';
                var digits = isNote ? id[1..] : new string(id.SkipWhile(c => !char.IsDigit(c)).ToArray());
                if (!int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var num) || num < 1) continue;
                if (isNote)
                {
                    if (unboundUserNotes || userNoteTimes != null && num <= userNoteTimes.Count
                        && (includedUserNotes == null || num <= includedUserNotes.Count && includedUserNotes[num - 1]))
                        noteSet.Add(num);
                }
                else if (num <= times.Count)
                {
                    lineSet.Add(num);
                }
            }
            return (lineSet, noteSet);
        }
        int Support(JsonNode? v)
        {
            var (l, u) = Evidence(v);
            return l.Count + (unboundUserNotes ? 0 : u.Count);
        }
        double? Time(JsonNode? v)
        {
            var (l, u) = Evidence(v);
            double? min = null;
            foreach (var n in l)
            {
                var sec = times[n - 1];
                min = min == null ? sec : Math.Min(min.Value, sec);
            }
            if (!unboundUserNotes && userNoteTimes != null)
            {
                foreach (var n in u)
                {
                    if (userNoteTimes[n - 1] is { } sec)
                        min = min == null ? sec : Math.Min(min.Value, sec);
                }
            }
            return min;
        }
        List<int>? NoteRefs(JsonNode? v)
        {
            var (_, u) = Evidence(v);
            return u.Count == 0 ? null : u.Order().ToList();
        }

        var n = new MeetingNotes { Summary = Str(root["summary"]), TemplateId = template.Id };
        var title = Str(root["title"]).Trim('"', '“', '”', '「', '」', '《', '》');
        n.Title = title.Length == 0 ? null : title;
        foreach (var tn in root["topics"] as JsonArray ?? [])
        {
            if (tn is not JsonObject t) continue;
            var tt = Str(t["title"]);
            if (tt.Length == 0) continue;
            Fishbone? fish = null;
            if (t["fishbone"] is JsonObject f)
            {
                var branches = new List<FishboneBranch>();
                foreach (var bn in f["branches"] as JsonArray ?? [])
                {
                    if (bn is not JsonObject br) continue;
                    var label = Str(br["label"]);
                    if (label.Length > 0)
                        branches.Add(new FishboneBranch { Label = label, Detail = Str(br["detail"]), T = Num(br["t"]), Support = Support(br["evidence"]) });
                }
                if (branches.Count >= 2) fish = new Fishbone { Question = Str(f["question"]), Branches = branches };
            }
            var points = new List<string>();
            var pointTimes = new List<double?>();
            var pointRefs = new List<List<int>?>();
            foreach (var pn in t["points"] as JsonArray ?? [])
            {
                var text = pn is JsonObject po ? Str(po["text"]) : Str(pn);
                if (text.Length == 0) continue;
                points.Add(text);
                pointTimes.Add(pn is JsonObject po2 ? Time(po2["evidence"]) : null);
                pointRefs.Add(pn is JsonObject po3 ? NoteRefs(po3["evidence"]) : null);
            }
            n.Topics.Add(new NoteTopic
            {
                Start = Num(t["start"]) ?? startedAt,
                Title = tt,
                Summary = Str(t["summary"]),
                Points = points,
                Fishbone = fish,
                PointTimes = pointTimes.Any(x => x != null) ? pointTimes : null,
                PointUserNoteRefs = pointRefs.Any(x => x != null) ? pointRefs : null,
            });
        }
        List<NoteItem> Items(string key)
        {
            var list = new List<NoteItem>();
            foreach (var x in root[key] as JsonArray ?? [])
            {
                // Plain strings are fine too: some models flatten simple lists.
                if (x is JsonValue)
                {
                    var plain = Str(x);
                    if (plain.Length > 0) list.Add(new NoteItem { Text = plain });
                    continue;
                }
                if (x is not JsonObject i) continue;
                var text = Str(i["text"]);
                var owner = Str(i["owner"]);
                var due = Str(i["due"]);
                if (text.Length > 0)
                    list.Add(new NoteItem
                    {
                        Text = text, Owner = owner.Length == 0 || owner == "null" ? null : owner,
                        Due = due.Length == 0 || due == "null" ? null : due,
                        Support = Support(i["evidence"]), T = Time(i["evidence"]),
                        UserNoteRefs = NoteRefs(i["evidence"]),
                    });
            }
            return list;
        }
        n.Sections = template.Sections.Select(s => new NoteSection { Key = s.Key, Title = s.Title, Style = s.Style, Items = Items(s.Key) }).ToList();
        n.Conclusions = n.Sections.FirstOrDefault(s => s.Key == "conclusions")?.Items ?? [];
        n.Todos = n.Sections.FirstOrDefault(s => s.Key == "todos")?.Items ?? [];
        foreach (var x in root["terms"] as JsonArray ?? [])
        {
            if (x is not JsonObject t) continue;
            var name = Str(t["name"]);
            if (name.Length == 0) continue;
            var heard = (t["heard"] as JsonArray ?? []).Select(Str).Where(h => h.Length > 0 && h != name).ToList();
            n.Terms.Add(new NoteTerm { Name = name, Note = Str(t["note"]), Heard = heard });
        }
        // The model keeps every term it ever had: bound the glossary, keeping the misheard ones.
        if (n.Terms.Count > 20) n.Terms = NoteTerm.Ordered(n.Terms).Take(20).ToList();
        return n.IsEmpty ? null : n;
    }

    /// The model echoes points it already had without evidence: keep the times they had.
    public static void CarryTimes(MeetingNotes old, MeetingNotes next)
    {
        var known = new Dictionary<string, double>();
        foreach (var t in old.Topics)
            for (var i = 0; i < t.Points.Count; i++)
                if (t.PointTime(i) is { } x) known[t.Points[i]] = x;
        foreach (var t in next.Topics)
        {
            var times = t.Points.Select((p, i) =>
            {
                var c = new[] { t.PointTime(i), known.TryGetValue(p, out var k) ? k : (double?)null }.Where(v => v != null).ToList();
                return c.Count == 0 ? null : c.Min();
            }).ToList();
            t.PointTimes = times.Any(v => v != null) ? times : null;
        }
        var items = new Dictionary<string, double>();
        foreach (var i in old.Parts().SelectMany(s => s.Items))
            if (i.T is { } t && !items.ContainsKey(i.Text)) items[i.Text] = t;
        foreach (var i in next.Parts().SelectMany(s => s.Items))
            if (items.TryGetValue(i.Text, out var t)) i.T = i.T is { } x ? Math.Min(x, t) : t;
    }
}

/// Keeps the live session's notes up to date: every ~45 s with new speech, one AI call sends the
/// current notes plus the new lines and gets the whole updated notes back as JSON. A failed or odd
/// reply never replaces good notes. UI-free; the notes window listens to `Changed`.
public sealed class NotesEngine
{
    public enum State { Idle, Updating, NoKey, InvalidKey, RateLimited, Failed }

    public MeetingNotes Notes { get; private set; } = new();
    public State Status { get; private set; } = State.Idle;
    public string? ShownId { get; private set; }
    public string? GeneratingId { get; private set; }
    public event Action? Changed;

    /// The language notes are written in (English name).
    public Func<string> Language = () => "Simplified Chinese";
    /// The user's glossary: notes use its spellings.
    public Glossary? Terms { get; set; }

    /// The template a meeting's notes follow: the one picked for it, else the default.
    public Func<Session, NoteTemplate> Template = _ => NoteTemplates.BuiltIn[0];

    /// 开会时实时整理纪要: off, nothing goes to the AI while the meeting runs (the notes come once at
    /// the end, or when asked for).
    public Func<bool> Live = () => true;

    private readonly AiClient ai;
    private readonly SessionStore store;
    private string? sessionId;
    private Timer? timer;
    private readonly SemaphoreSlim updateGate = new(1, 1);
    private DateTime lastAttempt = DateTime.MinValue;
    /// Live updates failed in a row (reset by one that works).
    private int failures;
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(45);

    public NotesEngine(AiClient ai, SessionStore store)
    {
        this.ai = ai;
        this.store = store;
    }

    /// Names for the translation glossary: "江充 (heard as 江松, 江冲)".
    public IReadOnlyList<string> Glossary => Notes.Terms.Take(30)
        .Select(t => t.Heard.Count == 0 ? $"{t.Name} ({t.Note})" : $"{t.Name} ({t.Note}; misheard as {string.Join(", ", t.Heard)})").ToList();

    public void Begin(string id)
    {
        sessionId = id;
        ShownId = id;
        Notes = store.Get(id)?.Notes ?? new MeetingNotes();
        Status = ai.HasKey ? State.Idle : State.NoKey;
        lastAttempt = DateTime.Now;
        failures = 0;
        timer?.Dispose();
        timer = new Timer(_ => Tick(), null, 5000, 5000);
        Changed?.Invoke();
    }

    public void Finish(bool generateFinal = true)
    {
        timer?.Dispose();
        timer = null;
        var id = sessionId;
        sessionId = null;
        if (id != null && generateFinal) _ = Update(id, final: true);
    }

    public void Show(string id)
    {
        ShownId = id;
        Notes = store.Get(id)?.Notes ?? new MeetingNotes();
        Changed?.Invoke();
    }

    public void Generate(string id) => _ = Update(id, final: true);

    public void UpdateNow()
    {
        if (sessionId is { } id) _ = Update(id, final: false);
    }

    private void Tick()
    {
        if (Status is State.NoKey or State.InvalidKey && ai.Usable) Status = State.Idle;
        if (Status == State.Idle && !ai.HasKey) { Status = State.NoKey; Changed?.Invoke(); }
        var id = sessionId;
        if (id == null || updateGate.CurrentCount == 0 || !Live()) return;
        var s = store.Get(id);
        if (s == null || s.Lines.Count <= Notes.Covered) return;
        // First notes as soon as there is something to say, then every 45 s. After failures (a slow
        // or overloaded service timing out) wait longer each time, up to 5 minutes, so the service
        // isn't kept busy with requests that will time out too.
        var backoff = failures == 0 ? TimeSpan.Zero : TimeSpan.FromSeconds(Math.Min(300, Interval.TotalSeconds * Math.Pow(2, failures - 1)));
        var due = (Notes.IsEmpty ? s.Lines.Count >= 3 || DateTime.Now - lastAttempt > TimeSpan.FromSeconds(20)
                                 : DateTime.Now - lastAttempt >= Interval)
                  && DateTime.Now - lastAttempt >= backoff;
        if (due) _ = Update(id, final: false);
    }

    public Task Update(string id, bool final) => Update(id, final, CancellationToken.None);

    /// Each final pass awaits its own result; abandoning a queued manual pass never cancels another pass.
    public async Task<NotesImportResult> Update(string id, bool final, CancellationToken ct,
        NoteTemplate? selectedTemplate = null, Action<string>? onProgress = null,
        bool keepExistingActive = true, IReadOnlyList<NoteTemplate>? customTemplates = null)
    {
        if (final) await updateGate.WaitAsync(ct).ConfigureAwait(false);
        else if (!await updateGate.WaitAsync(0, ct).ConfigureAwait(false))
            return new(false, "另一次纪要整理正在进行。");

        try
        {
            // A free semaphore completes inline; never build a long prompt on the caller's dispatcher.
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            onProgress?.Invoke("正在准备逐字稿和词库…");
            ct.ThrowIfCancellationRequested();
            var session = store.SnapshotForGeneration(id);
            if (session == null || !session.HasContent) return new(false, "该会议暂无逐字稿或手记。");
            if (!ai.HasKey) { Status = State.NoKey; return new(false, "尚未配置云端 API Key。"); }
            lastAttempt = DateTime.Now;
            Status = State.Updating;
            if (final) GeneratingId = id;
            Changed?.Invoke();

            var lines = session.Lines;
            var userNotes = session.UserNotes;
            var source = final ? new NoteGenerationSource(session) : null;
            var userNoteTimes = source?.NoteTimes ?? userNotes?.Select(x => x.T).ToArray();
            var template = selectedTemplate ?? Template(session);
            var based = final ? new MeetingNotes() : session.Notes ?? new MeetingNotes();
            // Notes written with another template start over: their parts don't fit this one.
            if (!based.IsEmpty && (based.TemplateId ?? NoteTemplates.DefaultId) != template.Id) based = new MeetingNotes();
            var from = final ? 0 : Math.Min(based.Covered, lines.Count);
            var lang = Language();
            var names = SpeakerLabels.Names(new Session { Lines = lines, VoiceNames = session.VoiceNames, VoiceGuesses = session.VoiceGuesses });
            var started = DateTime.Now;
            var current = ai.Current;
            var preset = current?.Info;
            var modelName = current?.Model;
            var primaryBudget = final
                ? Math.Max(NotesBatch.MaxPromptChars, preset?.ResolveNotesPromptChars(modelName) ?? NotesBatch.MaxPromptChars)
                : NotesBatch.MaxPromptChars;
            var allowThinking = final;
            var baseTimeout = final ? TimeSpan.FromSeconds(360) : TimeSpan.FromSeconds(90);
            // Rough upper bound to avoid constructing a multi-megabyte prompt before checking exact Length.
            var estimate = lines.Skip(Math.Max(0, from - 2)).Sum(l => (long)l.Src.Length + 28)
                + (userNotes?.Sum(n => (long)(n.Text?.Length ?? 0) + 20) ?? 0)
                + (final ? 0 : JsonSerializer.Serialize(based, Json.Options).Length);
            // The user's glossary: the words this meeting mentions, written their way (check both transcript and user notes).
            var glossaryInput = userNotes is { Count: > 0 }
                ? string.Join("\n", lines.Select(l => l.Src).Concat(userNotes.Select(n => n.Text)))
                : string.Join("\n", lines.Select(l => l.Src));
            var mine = Terms?.ForNotes(glossaryInput, template.Id, ct) ?? [];
            var glossary = mine.Count == 0 ? ""
                : "\n\nThe user's glossary — always write these exactly so; a word that sounds like one of them is that word: " + string.Join("; ", mine);

            async Task<string> CallChatAsync(string text, int? maxTokens, bool jsonMode)
            {
                var instruction = $"Update the notes. Write them in {lang}.";
                try
                {
                    return await ai.Chat(text, instruction, AiClient.Priority.Notes,
                        json: jsonMode, maxTokens: maxTokens, timeout: baseTimeout, ct: ct, allowThinking: allowThinking);
                }
                catch (AiException e) when (final && e.Failure == AiFailure.EmptyReply && jsonMode)
                {
                    // Some providers/models blank out response_format=json_object replies when reasoning emits prose;
                    // retry once with plain prompt-enforced JSON so native model capability is preserved.
                    Log.Debug("notes: empty reply in json_object mode, retrying once without response_format");
                    return await ai.Chat(text, instruction, AiClient.Priority.Notes,
                        json: false, maxTokens: maxTokens, timeout: baseTimeout, ct: ct, allowThinking: allowThinking);
                }
                catch (AiException e) when (final && e.Failure == AiFailure.Truncated && maxTokens == null)
                {
                    // The server applied a small default output cap when max_tokens was omitted; query the model's
                    // declared max_output_tokens from GET /models (or preset fallback) and retry once.
                    var declared = await ai.QueryModelMaxOutputTokensAsync(ct);
                    var retryMax = declared ?? preset?.ResolveFallbackMaxTokens(modelName) ?? 32768;
                    Log.Debug($"notes: truncated with server default max_tokens, retrying once with maxTokens={retryMax} (fromModels={declared.HasValue})");
                    onProgress?.Invoke("纪要较长，正在按模型最大输出上限重试…");
                    try
                    {
                        return await ai.Chat(text, instruction, AiClient.Priority.Notes,
                            json: jsonMode, maxTokens: retryMax, timeout: baseTimeout, ct: ct, allowThinking: allowThinking);
                    }
                    catch (AiException retryErr) when (retryErr.Failure == AiFailure.Http && retryErr.Code is 400 or 413 or 422)
                    {
                        Log.Debug($"notes: explicit maxTokens={retryMax} rejected with HTTP {retryErr.Code}");
                        throw e;
                    }
                }
            }

            int? lastSinglePromptLen = null;
            async Task<MeetingNotes?> RunWithBudgetAsync(int budget, int? maxTokens, bool jsonMode)
            {
                // Do not union rejected tiers or the oversized single-prompt estimate
                // with the set of notes actually sent in the successful pass.
                source?.Reset();
                var prompt = estimate <= budget * 2L
                    ? NotesPrompt.Build(based, lines, from, lang, final, names, template, session.StartedAt, ct: ct,
                        userNotes: userNotes, onUserNote: source == null ? null : source.Include) + glossary : null;
                if (prompt == null || prompt.Length > budget)
                {
                    source?.Reset();
                    lastSinglePromptLen = null;
                    onProgress?.Invoke("正在分段整理长会议…");
                    return await NotesBatch.Generate(lines, lang, names, template, session.StartedAt,
                        p => CallChatAsync(p, maxTokens, jsonMode),
                        finalChat: p => CallChatAsync(p, maxTokens, jsonMode),
                        ct: ct, glossary: glossary, maxPromptChars: budget, onProgress: onProgress, userNotes: userNotes, source: source);
                }
                lastSinglePromptLen = prompt.Length;
                onProgress?.Invoke("正在等待云端 API 返回纪要…");
                var lineTimes = source?.LineTimes ?? lines.Select(l => l.T).ToArray();
                var startT = lines.FirstOrDefault()?.T ?? userNoteTimes?.FirstOrDefault(t => t.HasValue) ?? 0;
                for (var attempt = 1; attempt <= (final ? 2 : 1); attempt++)
                {
                    ct.ThrowIfCancellationRequested();
                    var raw = await CallChatAsync(prompt, maxTokens, jsonMode);
                    var parsed = NotesPrompt.Parse(NotesBatch.CompactJson(raw), lineTimes, startT, template, userNoteTimes, source?.Included)
                                 ?? NotesPrompt.Parse(raw, lineTimes, startT, template, userNoteTimes, source?.Included);
                    if (parsed == null) throw new AiException(AiFailure.Parse);
                    if (NotesPrompt.Written(parsed, lang)) return parsed;
                    Log.Debug($"notes: reply not in {lang} (attempt {attempt}), dropped");
                }
                return null;
            }

            // Final notes run unbounded (max_tokens omitted, native thinking preserved) so the model follows
            // the template specification at full capability. Live incremental updates stay lightweight (24K/6K).
            int? initialMaxTokens = final ? null : 6000;
            MeetingNotes? next = null;
            var budgetTiers = new List<int> { primaryBudget };
            if (primaryBudget > 64000) budgetTiers.Add(64000);
            if (primaryBudget > NotesBatch.MaxPromptChars) budgetTiers.Add(NotesBatch.MaxPromptChars);

            for (var t = 0; t < budgetTiers.Count; t++)
            {
                var tierBudget = budgetTiers[t];
                try
                {
                    next = await RunWithBudgetAsync(tierBudget, initialMaxTokens, jsonMode: true);
                    break;
                }
                catch (AiException e) when (final && e.Failure == AiFailure.Http && e.Code is 400 or 413 or 422)
                {
                    // Skip redundant larger tiers that would send the exact same single-pass prompt length.
                    while (t + 1 < budgetTiers.Count && lastSinglePromptLen is { } sentLen && budgetTiers[t + 1] >= sentLen)
                        t++;

                    if (t + 1 < budgetTiers.Count)
                    {
                        Log.Debug($"notes: HTTP {e.Code} at budget={tierBudget}, stepping down to {budgetTiers[t + 1]}");
                        continue;
                    }
                    // Legacy gateway fallback: some older OpenAI-compatible proxies reject requests without max_tokens
                    // or reject response_format=json_object during thinking.
                    if (e.Code is 400 or 422 && initialMaxTokens == null)
                    {
                        var compatTokens = await ai.QueryModelMaxOutputTokensAsync(ct) ?? preset?.NotesMaxTokens ?? 8192;
                        Log.Debug($"notes: HTTP {e.Code} with unbounded request, retrying compatibility mode (maxTokens={compatTokens}, jsonMode=false)");
                        next = await RunWithBudgetAsync(tierBudget, compatTokens, jsonMode: false);
                        break;
                    }
                    throw;
                }
            }
            ct.ThrowIfCancellationRequested();
            if (next == null)
            {
                Log.Debug("notes: no usable reply, kept the previous notes");
                Status = State.Failed;
                if (!final) failures++;
                return new(false, "云端纪要的语言与目标语言不符，已保留原纪要。");
            }
            if (!final) failures = 0;
            NotesPrompt.CarryTimes(based, next);
            if (next.Title == null)
            {
                var prevTitle = (id == ShownId ? Notes : session.Notes)?.Title;
                if (prevTitle != null && !prevTitle.StartsWith("原文摘录", StringComparison.Ordinal)
                    && !prevTitle.StartsWith("Source excerpts", StringComparison.OrdinalIgnoreCase))
                    next.Title = prevTitle;
            }
            next.Covered = lines.Count;
            next.UsedUserNotes = final ? source!.Count : userNotes is { Count: > 0 } ? userNotes.Count : null;
            next.UpdatedAt = DateTime.UtcNow;
            next.Final = final;
            next.IsLiveDraft = !final;
            // Check inside the store lock, immediately before committing. Once committed,
            // a later cancel must not turn this successful pass into a reported cancellation.
            onProgress?.Invoke("正在保存纪要…");
            NoteVersion? committedVersion = null;
            var adopted = true;
            if (final)
            {
                var elapsedMs = Math.Max(1, (long)(DateTime.Now - started).TotalMilliseconds);
                var engineLabel = string.IsNullOrWhiteSpace(ai.Describe) ? "在线云端 API" : ai.Describe;
                var meta = new NoteVersionMeta(
                    NoteVersionSource.Cloud,
                    engineLabel,
                    template.Id,
                    template.Name,
                    lang,
                    elapsedMs);
                if (!store.TryCommitNotesVersion(id, next, meta, keepExistingActive, ct, out committedVersion, out adopted, customTemplates, source))
                {
                    Status = State.Failed;
                    return new(false, "纪要未能保存，请检查会议记录是否存在、磁盘空间和写入权限。");
                }
            }
            if (!final) store.SetNotes(id, next);
            if (id == ShownId) Notes = adopted ? next : (store.Get(id)?.Notes ?? next);
            Status = State.Idle;
            Log.Debug($"notes: {(final ? "final" : "live")} update {lines.Count - from} new lines → {next.Topics.Count} topics in {(int)(DateTime.Now - started).TotalSeconds} s (v{committedVersion?.Seq ?? 0}, adopted={adopted})");
            var msg = !adopted && committedVersion != null
                ? $"已生成新版本 v{committedVersion.Seq}，原采用版已保留"
                : "已通过云端 API 生成纪要";
            return new(true, msg, next, next.Topics.Count, next.Conclusions.Count, next.Todos.Count, next.Terms.Count,
                committedVersion?.Id, committedVersion?.Seq ?? 0, adopted);
        }
        catch (Exception e) when (ct.IsCancellationRequested && e is OperationCanceledException or AiException)
        {
            Status = State.Idle;
            throw new OperationCanceledException(ct);
        }
        catch (AiException e)
        {
            Status = e.Failure switch
            {
                AiFailure.InvalidKey => State.InvalidKey,
                AiFailure.RateLimited => State.RateLimited,
                AiFailure.NoKey => State.NoKey,
                _ => State.Failed,
            };
            if (!final) failures++;
            Log.Debug($"notes: update failed {e.Failure}" + (final ? "" : $" ({failures} in a row)"));
            return new(false, e.Failure switch
            {
                AiFailure.InvalidKey => "云端 API Key 无效或无权限。",
                AiFailure.NoKey => "尚未配置云端 API Key。",
                AiFailure.RateLimited => "云端 API 触发限流，请稍后再试。",
                AiFailure.EmptyReply => "云端模型未返回纪要正文，请检查模型设置或更换模型后再试。",
                AiFailure.Truncated => "云端纪要输出过长被截断，已保留原纪要；可重试或换用更精简的模板。",
                AiFailure.Parse => "云端纪要格式或内容不符合要求，未能整理为有效纪要。",
                AiFailure.Timeout => "云端 API 请求超时，请稍后再试。",
                AiFailure.Network => "未能连接云端 API，请检查网络和服务地址。",
                _ => "云端 API 生成失败，请检查服务配置。",
            });
        }
        catch (Exception e)
        {
            Status = State.Failed;
            if (!final) failures++;
            Log.Debug($"notes: update failed {e.GetType().Name}");
            return new(false, "云端 API 生成失败。");
        }
        finally
        {
            if (final && GeneratingId == id) GeneratingId = null;
            updateGate.Release();
            Changed?.Invoke();
        }
    }
}
