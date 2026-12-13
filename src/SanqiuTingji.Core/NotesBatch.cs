using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SanqiuTingji;

/// Bounded map/reduce over original evidence ids. Nothing is persisted until the root succeeds.
internal static class NotesBatch
{
    internal const int MaxPromptChars = 24000;
    private const int MaxResultChars = 6000;
    private const int PartNoteReserve = 220;
    private const string Merge = "\nOrdered partial notes (JSON), earliest first. Merge these into coherent, deduplicated full meeting notes. Preserve original L evidence ids and seconds from the original meeting start, never rebase times. Preserve all template sections, concrete figures, viewpoints, decisions, owners, and deadlines. Stay strictly faithful to the partial notes: do not invent unmentioned facts, workflows, reviews, owners, or exact dates, and do not upgrade an open discussion or proposal into a confirmed decision.\n";
    private const string MergeWithUserNotes = "\nOrdered partial notes (JSON), earliest first. Merge these into coherent, deduplicated full meeting notes. Preserve original L and N evidence ids and seconds from the original meeting start, never rebase times. Ensure every substantive point in the user's own notes (N1..Nk) is accurately reflected and used to resolve ASR errors, while keeping question/tentative notes out of confirmed decisions. Preserve all template sections, concrete figures, viewpoints, decisions, owners, and deadlines.\n";

    private sealed record Chunk(int StartLine, int EndLine, string Text);

    private static string OutputInstruction(bool largeBudget) => largeBudget
        ? "\nSummarize this segment thoroughly according to the template specification. Retain every template section, concrete facts, figures, viewpoints, decisions, owners, deadlines, and original evidence ids. Output compact minified JSON without extra indentation or line breaks.\n"
        : "\nKeep the entire JSON under 4500 characters (hard limit 6000), output compact minified JSON without extra indentation or line breaks, and retain every template section, concrete facts, figures, decisions, owners, deadlines, and original evidence ids.\n";

    internal static List<int> SelectUserNotesForRange(IReadOnlyList<UserNote>? userNotes, double minT, double maxT, bool includeUntimed)
    {
        var ids = new List<int>();
        if (userNotes == null || userNotes.Count == 0) return ids;
        for (var i = 0; i < userNotes.Count; i++)
        {
            var t = userNotes[i].T;
            if (t == null)
            {
                if (includeUntimed) ids.Add(i + 1);
            }
            else if (t.Value >= minT && t.Value <= maxT)
            {
                ids.Add(i + 1);
            }
        }
        return ids;
    }

    internal static async Task<MeetingNotes> Generate(
        IReadOnlyList<TranscriptLine> lines,
        string language,
        IReadOnlyDictionary<int, string>? names,
        NoteTemplate template,
        DateTime start,
        Func<string, Task<string>> chat,
        Func<string, Task<string>>? finalChat = null,
        CancellationToken ct = default,
        string glossary = "",
        int maxPromptChars = MaxPromptChars,
        Action<string>? onProgress = null,
        IReadOnlyList<UserNote>? userNotes = null, NoteGenerationSource? source = null)
    {
        ct.ThrowIfCancellationRequested();
        var budget = Math.Max(MaxPromptChars, maxPromptChars);
        var largeBudget = budget > MaxPromptChars;
        var numbers = SpeakerLabels.Numbers(lines);
        var suffix = string.IsNullOrEmpty(glossary) ? "" : glossary;
        var hasUserNotes = userNotes is { Count: > 0 };
        var mergeText = hasUserNotes ? MergeWithUserNotes : Merge;
        var promptHead = NotesPrompt.Build(new MeetingNotes(), lines, 0, language, true, names, template, start, "", numbers, ct,
            userNotesOverride: hasUserNotes ? "[N1 补充] x" : null);
        var output = OutputInstruction(largeBudget);
        var overhead = Math.Max(mergeText.Length, PartNoteReserve);

        // Two maximum-size child replies (plus "\n\n" separator) must fit at every reduction level.
        var capacity = budget - promptHead.Length - output.Length - suffix.Length - overhead;
        if (capacity < 2 * MaxResultChars + 2 && suffix.Length > 0)
        {
            var roomForGlossary = budget - promptHead.Length - output.Length - overhead - (2 * MaxResultChars + 2);
            suffix = roomForGlossary > 64 ? suffix[..roomForGlossary] : "";
            capacity = budget - promptHead.Length - output.Length - suffix.Length - overhead;
        }
        if (capacity < 2 * MaxResultChars + 2) throw new AiException(AiFailure.Parse);

        // Reserve bounded budget for user notes so both map chunks and reduce merges stay strictly within budget.
        var userNotesBudget = 0;
        var fullUserNotesText = "";
        if (hasUserNotes)
        {
            var fullRaw = NotesPrompt.FormatUserNotes(userNotes);
            var availableForNotes = Math.Max(0, capacity - (2 * MaxResultChars + 2));
            userNotesBudget = Math.Min(fullRaw.Length, Math.Min(Math.Max(1200, budget / 5), availableForNotes));
            fullUserNotesText = userNotesBudget > 0 ? NotesPrompt.FormatUserNotes(userNotes, maxChars: userNotesBudget,
                onUserNote: source == null ? null : source.Include) : "";
            capacity -= fullUserNotesText.Length;
        }
        // For large-context cloud models, do not impose an artificial 19K cap: allow the full half-window
        // so partial summaries follow the template specification freely.
        var maxPartChars = largeBudget ? Math.Max(MaxResultChars, (capacity - 2) / 2) : MaxResultChars;

        var chunks = new List<Chunk>();
        var buffer = new StringBuilder();
        var chunkStartLine = 1;
        var chunkEndLine = 1;
        void FlushChunk()
        {
            chunks.Add(new Chunk(chunkStartLine, chunkEndLine, buffer.ToString(0, buffer.Length - 1)));
            buffer.Clear();
        }
        for (var i = 0; i < lines.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var line = lines[i];
            var lineNo = i + 1;
            var who = line.Speaker == "me" ? "你" : numbers.TryGetValue(line.Id, out var n)
                ? names != null && names.TryGetValue(n, out var name) ? name : $"发言人{n}"
                : numbers.Count == 0 ? "对方" : "未识别";
            var prefix = $"[L{lineNo} {TranscriptExport.Clock(line.T)} {who}] ";
            if (prefix.Length + 2 >= capacity) throw new AiException(AiFailure.Parse);
            var offset = 0;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var room = capacity - buffer.Length - prefix.Length - 1;
                if (room < 2)
                {
                    FlushChunk();
                    continue;
                }
                if (buffer.Length == 0) chunkStartLine = lineNo;
                chunkEndLine = lineNo;
                var count = Math.Min(room, line.Src.Length - offset);
                // Keep UTF-16 surrogate pairs intact across requests.
                if (count > 0 && offset + count < line.Src.Length && char.IsHighSurrogate(line.Src[offset + count - 1])) count--;
                buffer.Append(prefix).Append(line.Src, offset, count).Append('\n');
                offset += count;
                if (offset < line.Src.Length) FlushChunk();
                if (offset >= line.Src.Length) break;
            }
        }
        if (buffer.Length > 0) FlushChunk();
        if (chunks.Count == 0 && hasUserNotes)
            chunks.Add(new Chunk(0, 0, ""));

        var times = lines.Select(l => l.T).ToList();
        var userNoteTimes = hasUserNotes ? userNotes!.Select(n => n.T).ToList() : null;
        var startTime = lines.FirstOrDefault()?.T ?? userNoteTimes?.FirstOrDefault(t => t.HasValue) ?? 0;
        ExceptionDispatchInfo? failure = null;

        async Task<string> Request(string prompt, bool root)
        {
            if (prompt.Length > budget) throw new AiException(AiFailure.Parse);
            string? bestOversized = null;
            for (var attempt = 0; attempt < 2; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                Volatile.Read(ref failure)?.Throw();
                try
                {
                    var raw = await (root ? finalChat ?? chat : chat)(prompt);
                    ct.ThrowIfCancellationRequested();
                    if (string.IsNullOrWhiteSpace(raw)) throw new AiException(AiFailure.EmptyReply);
                    var compact = CompactJson(raw);
                    var compactParsed = NotesPrompt.Parse(compact, times, startTime, template, userNoteTimes);
                    var parsed = compactParsed ?? NotesPrompt.Parse(raw, times, startTime, template, userNoteTimes);
                    var candidate = compactParsed != null ? compact : raw;
                    if (parsed != null && NotesPrompt.Written(parsed, language))
                    {
                        if (root || candidate.Length <= maxPartChars) return candidate;
                        if (bestOversized == null || candidate.Length < bestOversized.Length)
                            bestOversized = candidate;
                        Log.Debug($"notes: part reply oversized ({raw.Length} raw / {candidate.Length} compact chars, limit {maxPartChars}, attempt {attempt + 1})");
                    }
                    else
                    {
                        // Why, without the content: a reply cut off or in another language.
                        Log.Debug($"notes: {(root ? "final" : "part")} reply not used ({raw.Length} chars, " +
                                  $"{(parsed == null ? "not notes JSON" : "not in " + language)}, attempt {attempt + 1})");
                    }
                }
                catch (AiException e) when (attempt == 0 && e.Failure is AiFailure.Timeout or AiFailure.Network or AiFailure.Parse) { }
                if (attempt == 0) await Task.Delay(250, ct);
            }

            // Never throw away a valid, detailed partial JSON just because it exceeded maxPartChars.
            if (!root && bestOversized != null)
            {
                var condensed = await CondensePartialAsync(bestOversized, maxPartChars, budget, language, times, startTime, template, chat, ct, userNoteTimes);
                if (condensed != null) return condensed;
            }
            throw new AiException(AiFailure.Parse);
        }

        async Task<List<string>> Run(IReadOnlyList<Chunk> inputs, bool merge, bool root, int round)
        {
            var results = new string[inputs.Count];
            // Fixed workers bound both active requests and task allocation for very long meetings.
            var index = -1;
            var completed = 0;
            if (!merge && inputs.Count > 1)
                onProgress?.Invoke($"正在分段整理长会议（0/{inputs.Count} 段）…");
            else if (merge)
                onProgress?.Invoke(root ? "正在合并生成完整纪要…" : $"正在合并分段纪要（第 {round} 轮）…");

            await Task.WhenAll(Enumerable.Range(0, Math.Min(2, inputs.Count)).Select(async _ =>
            {
                int i;
                while (Volatile.Read(ref failure) == null && (i = Interlocked.Increment(ref index)) < inputs.Count)
                {
                    ct.ThrowIfCancellationRequested();
                    var item = inputs[i];
                    string? notesForCall = null;
                    if (hasUserNotes && userNotesBudget > 0)
                    {
                        if (merge || inputs.Count == 1 || lines.Count == 0)
                        {
                            // Full user notes guaranteed in single-pass and every merge/root pass so nothing is lost.
                            notesForCall = fullUserNotesText;
                        }
                        else
                        {
                            var minT = i == 0 ? double.NegativeInfinity : times[Math.Max(0, item.StartLine - 1)] - 30;
                            var maxT = i == inputs.Count - 1 ? double.PositiveInfinity : times[Math.Min(times.Count - 1, item.EndLine - 1)] + 30;
                            var picked = SelectUserNotesForRange(userNotes, minT, maxT, includeUntimed: false);
                            notesForCall = picked.Count > 0 ? NotesPrompt.FormatUserNotes(userNotes, picked, userNotesBudget,
                                source == null ? null : source.Include) : "";
                        }
                    }
                    var prompt = NotesPrompt.Build(new MeetingNotes(), lines, 0, language, true, names, template, start,
                        merge ? mergeText + item.Text : (lines.Count == 0 ? null : item.Text), numbers, ct,
                        userNotesOverride: notesForCall);
                    var partNote = !merge && inputs.Count > 1
                        ? $"\nPart {i + 1} of {inputs.Count} (lines L{item.StartLine}-L{item.EndLine}) of a longer meeting. Capture all concrete facts, decisions, viewpoints, and open issues from this segment.\n"
                        : "";
                    var fullPrompt = prompt + partNote + (root ? "" : output) + suffix;
                    try
                    {
                        results[i] = await Request(fullPrompt, root);
                        var done = Interlocked.Increment(ref completed);
                        if (!merge && inputs.Count > 1 && done < inputs.Count)
                            onProgress?.Invoke($"正在分段整理长会议（{done}/{inputs.Count} 段）…");
                    }
                    catch (Exception ex)
                    {
                        var first = Interlocked.CompareExchange(ref failure, ExceptionDispatchInfo.Capture(ex), null);
                        first?.Throw();
                        throw;
                    }
                }
            }));
            return results.ToList();
        }

        var level = await Run(chunks, false, chunks.Count == 1, 0);
        var mergeRound = 1;
        while (level.Count > 1)
        {
            var groups = new List<Chunk>();
            for (var i = 0; i < level.Count; i += 2)
            {
                ct.ThrowIfCancellationRequested();
                groups.Add(new Chunk(0, 0, string.Join("\n\n", level.Skip(i).Take(2))));
            }
            level = await Run(groups, true, groups.Count == 1, mergeRound++);
        }
        ct.ThrowIfCancellationRequested();
        return NotesPrompt.Parse(level[0], times, startTime, template, userNoteTimes, source?.Included)!;
    }

    private static async Task<string?> CondensePartialAsync(
        string oversizedJson,
        int maxPartChars,
        int budget,
        string language,
        List<double> times,
        double startTime,
        NoteTemplate template,
        Func<string, Task<string>> chat,
        CancellationToken ct,
        IReadOnlyList<double?>? userNoteTimes = null)
    {
        var target = (int)(maxPartChars * 0.85);
        var condensePrompt =
            $"Tighten the wording of this partial meeting notes JSON so the entire minified JSON is under {target} characters (hard limit {maxPartChars}). " +
            $"Keep all key facts, figures, topics, decisions, todos, owners, deadlines, template sections, and original L/N evidence ids. " +
            $"Do not invent anything. Write in {language}. Output compact JSON only, no markdown or indentation.\n\n" +
            oversizedJson;

        if (condensePrompt.Length <= budget)
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                var raw = await chat(condensePrompt);
                ct.ThrowIfCancellationRequested();
                if (!string.IsNullOrWhiteSpace(raw))
                {
                    var compact = CompactJson(raw);
                    var parsed = NotesPrompt.Parse(compact, times, startTime, template, userNoteTimes);
                    if (parsed != null && NotesPrompt.Written(parsed, language) && compact.Length <= maxPartChars)
                    {
                        Log.Debug($"notes: condensed oversized partial {oversizedJson.Length} → {compact.Length} chars");
                        return compact;
                    }
                }
            }
            catch (AiException e) when (e.Failure is AiFailure.Timeout or AiFailure.Network or AiFailure.Parse or AiFailure.EmptyReply or AiFailure.Truncated)
            {
                /* Fall through to deterministic local trim. */
            }
        }

        var trimmed = TrimPartialJsonToFit(oversizedJson, maxPartChars);
        if (trimmed != null && trimmed.Length <= maxPartChars && NotesPrompt.Parse(trimmed, times, startTime, template, userNoteTimes) != null)
        {
            Log.Debug($"notes: trimmed oversized partial locally {oversizedJson.Length} → {trimmed.Length} chars");
            return trimmed;
        }
        return null;
    }

    /// Minifies a JSON reply (stripping optional markdown fences, indentation, and \uXXXX Chinese escapes)
    /// without dropping any semantic content.
    internal static string CompactJson(string raw)
    {
        var extracted = NotesWorkshop.ExtractJsonText(raw);
        if (string.IsNullOrWhiteSpace(extracted) || extracted[0] != '{') return extracted;
        try
        {
            using var doc = JsonDocument.Parse(extracted);
            using var ms = new MemoryStream(extracted.Length);
            using (var writer = new Utf8JsonWriter(ms, new JsonWriterOptions
            {
                Indented = false,
                Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            }))
            {
                doc.RootElement.WriteTo(writer);
            }
            return Encoding.UTF8.GetString(ms.ToArray());
        }
        catch (JsonException)
        {
            return extracted;
        }
    }

    /// Deterministically shrinks a valid oversized partial notes JSON so it fits the merge budget while
    /// staying valid JSON and keeping top topics, decisions, and todos intact.
    internal static string? TrimPartialJsonToFit(string json, int limit)
    {
        if (json.Length <= limit) return json;
        JsonObject? root;
        try { root = JsonNode.Parse(json) as JsonObject; }
        catch (JsonException) { return null; }
        if (root == null) return null;

        var serializerOptions = new JsonSerializerOptions
        {
            WriteIndented = false,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };
        string Serialize() => root.ToJsonString(serializerOptions);

        // 1. Drop empty arrays and null fields inside nested objects (rebuilt as empty arrays by Parse).
        PruneNullsAndEmptyFields(root);
        var current = Serialize();
        if (current.Length <= limit) return current;

        // 2. Drop optional fishbone diagrams inside topics first (lowest loss for merge).
        if (root["topics"] is JsonArray topicsForFish)
        {
            foreach (var t in topicsForFish.OfType<JsonObject>()) t.Remove("fishbone");
            current = Serialize();
            if (current.Length <= limit) return current;
        }

        // 3. Round-robin trim tail items from the largest non-essential arrays, keeping at least 1 item per array.
        for (var pass = 0; pass < 200 && current.Length > limit; pass++)
        {
            JsonArray? widest = null;
            foreach (var kv in root)
            {
                if (kv.Value is JsonArray arr && arr.Count > 1 && (widest == null || arr.Count > widest.Count))
                    widest = arr;
            }
            if (root["topics"] is JsonArray topicArr)
            {
                foreach (var t in topicArr.OfType<JsonObject>())
                {
                    if (t["points"] is JsonArray pts && pts.Count > 1 && (widest == null || pts.Count >= widest.Count))
                        widest = pts;
                }
            }
            if (widest == null) break;
            widest.RemoveAt(widest.Count - 1);
            current = Serialize();
        }
        if (current.Length <= limit) return current;

        // 4. Shorten the longest string leaf while keeping JSON structure intact.
        for (var pass = 0; pass < 100 && current.Length > limit; pass++)
        {
            if (!ShortenLongestString(root, current.Length - limit + 24)) break;
            current = Serialize();
        }
        return current.Length <= limit ? current : null;
    }

    private static void PruneNullsAndEmptyFields(JsonNode node)
    {
        if (node is JsonObject obj)
        {
            var keys = obj.Select(kv => kv.Key).ToList();
            foreach (var k in keys)
            {
                var v = obj[k];
                if (v == null) { obj.Remove(k); continue; }
                PruneNullsAndEmptyFields(v);
                if (v is JsonArray a && a.Count == 0 && k is not ("topics" or "todos" or "conclusions"))
                    obj.Remove(k);
                else if (v is JsonValue jv && jv.TryGetValue<string>(out var s) && s.Length == 0 && k != "summary")
                    obj.Remove(k);
            }
        }
        else if (node is JsonArray arr)
        {
            foreach (var item in arr)
                if (item != null) PruneNullsAndEmptyFields(item);
        }
    }

    private static bool ShortenLongestString(JsonNode root, int cut)
    {
        JsonObject? bestParent = null;
        string? bestKey = null;
        string bestValue = "";

        void Walk(JsonNode n)
        {
            if (n is JsonObject obj)
            {
                foreach (var kv in obj)
                {
                    if (kv.Value is JsonValue jv && jv.TryGetValue<string>(out var s) && s.Length > bestValue.Length && s.Length > 32)
                    {
                        bestParent = obj;
                        bestKey = kv.Key;
                        bestValue = s;
                    }
                    else if (kv.Value != null) Walk(kv.Value);
                }
            }
            else if (n is JsonArray arr)
            {
                foreach (var item in arr)
                    if (item != null) Walk(item);
            }
        }

        Walk(root);
        if (bestParent == null || bestKey == null) return false;
        var nextLen = Math.Max(24, bestValue.Length - Math.Max(cut, bestValue.Length / 4));
        if (nextLen >= bestValue.Length) return false;
        if (nextLen > 0 && char.IsHighSurrogate(bestValue[nextLen - 1])) nextLen--;
        bestParent[bestKey] = bestValue[..nextLen] + "…";
        return true;
    }
}
