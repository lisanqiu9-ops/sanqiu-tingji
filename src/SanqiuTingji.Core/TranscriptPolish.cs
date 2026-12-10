using SanqiuTingji.Localization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SanqiuTingji;

/// Contextual AI transcript polishing (text-only: audio never leaves the user's PC).
/// Fixes homophone errors, domain terminology, and dropped characters using the meeting title,
/// user glossary, manual user notes, and surrounding sentences, while preserving every line's
/// timestamp, speaker, id, and original `RawSrc` so changes are 100% reversible.
public static class TranscriptPolish
{
    public const int DefaultMaxLinesPerChunk = 45;
    public const int DefaultCloudChunkChars = 5500;
    public const int DefaultCliChunkChars = 7500;
    private const int ContextLeadLines = 3;

    public sealed record PolishChunk(
        int Index,
        int Total,
        int StartIndex,
        int EndIndex,
        IReadOnlyList<(string Tag, TranscriptLine Line)> Targets,
        string Prompt);

    public sealed record PolishEdit(string LineId, string Tag, string Before, string After);

    public sealed record PolishResult(
        bool Success,
        int EditedCount,
        int TotalLines,
        int ChunkCount,
        string Message);

    /// Builds ordered polishing prompts for a meeting's transcript, injecting glossary terms
    /// and manual user notes as high-confidence domain/factual anchors.
    public static List<PolishChunk> BuildChunks(
        Session session,
        Glossary? glossary = null,
        int maxLinesPerChunk = DefaultMaxLinesPerChunk,
        int maxChunkChars = DefaultCloudChunkChars)
    {
        if (session.Lines.Count == 0) return [];

        var lineCap = Math.Clamp(maxLinesPerChunk, 10, 120);
        var charCap = Math.Clamp(maxChunkChars, 1500, 24000);
        var numbers = SpeakerLabels.Numbers(session.Lines);
        var names = SpeakerLabels.Names(session);

        var ranges = new List<(int Start, int End)>();
        var cursor = 0;
        while (cursor < session.Lines.Count)
        {
            var start = cursor;
            var chars = 0;
            while (cursor < session.Lines.Count && cursor - start < lineCap)
            {
                var lineLen = session.Lines[cursor].Src.Length + 24;
                if (cursor > start && chars + lineLen > charCap) break;
                chars += lineLen;
                cursor++;
            }
            if (cursor == start) cursor++;
            ranges.Add((start, cursor - 1));
        }

        var glossaryBlock = BuildGlossaryHint(glossary, session.TemplateId);
        var userNotesBlock = BuildUserNotesHint(session);

        var chunks = new List<PolishChunk>(ranges.Count);
        for (var c = 0; c < ranges.Count; c++)
        {
            var (start, end) = ranges[c];
            var targets = new List<(string Tag, TranscriptLine Line)>(end - start + 1);
            var sb = new StringBuilder();

            sb.AppendLine("你是一名严谨的中文会议逐字稿校对专家。下方是本地语音识别（ASR）生成的会议逐字稿片段，请仅基于上下文、会议词库与用户手记修正明显的语音识别错误。");
            sb.AppendLine();
            sb.AppendLine("【严格规则】");
            sb.AppendLine("1. 只修正同音/近音错别字、行业专有名词误识、明显漏字/吞字、英文缩写拼写错误及影响语义的标点断句。");
            sb.AppendLine("2. 严禁改写原本已经正确或通顺的口语表达，严禁润色成书面公文腔，严禁增删/合并/拆分行，严禁编造讲话人未说过的内容。");
            sb.AppendLine("3. 凡是本就准确的句子，不要放进输出里；只输出确实需要修正的行。");
            sb.AppendLine("4. 遇到人名、产品名、数字、专业术语时，优先以【词库参考】和【用户手记】中的写法为准。");
            sb.AppendLine("5. 仅输出一个严格合法的 JSON 对象（不要输出任何解释或多余文字），格式如下：");
            sb.AppendLine("{\"edits\":[{\"id\":\"L12\",\"text\":\"修正后的完整该行文本\"}]}");
            sb.AppendLine("如果本段全部准确无需修改，输出：{\"edits\":[]}");

            if (!string.IsNullOrWhiteSpace(session.Title))
            {
                sb.AppendLine();
                sb.AppendLine($"【会议标题】{session.Title.Trim()}");
            }
            if (!string.IsNullOrEmpty(glossaryBlock))
            {
                sb.AppendLine();
                sb.AppendLine("【词库参考（括号内为常见误识）】");
                sb.Append(glossaryBlock);
            }
            if (!string.IsNullOrEmpty(userNotesBlock))
            {
                sb.AppendLine();
                sb.AppendLine("【用户手记（高置信人名/术语/数字参考，请勿照搬成不存在的发言）】");
                sb.Append(userNotesBlock);
            }

            // Include up to 3 preceding lines as read-only context for pronoun & terminology continuity.
            var ctxStart = Math.Max(0, start - ContextLeadLines);
            if (ctxStart < start)
            {
                sb.AppendLine();
                sb.AppendLine("【前文语境（只读参考，严禁修改）】");
                for (var i = ctxStart; i < start; i++)
                {
                    var l = session.Lines[i];
                    sb.AppendLine($"[CTX] {SpeakerLabels.Who(l, numbers, names)}: {l.Src}");
                }
            }

            sb.AppendLine();
            sb.AppendLine($"【待校对逐字稿（第 {c + 1}/{ranges.Count} 段）】");
            for (var i = start; i <= end; i++)
            {
                var l = session.Lines[i];
                var tag = $"L{i + 1}";
                targets.Add((tag, l));
                sb.AppendLine($"{tag} [{TranscriptExport.Clock(l.T)}] {SpeakerLabels.Who(l, numbers, names)}: {l.Src}");
            }

            chunks.Add(new PolishChunk(c + 1, ranges.Count, start, end, targets, sb.ToString()));
        }

        return chunks;
    }

    /// Parses and validates an AI polishing JSON reply against the chunk's target lines,
    /// rejecting hallucinated ids, blank replacements, no-op edits, or runaway rewrites.
    public static List<PolishEdit>? ParseEdits(string rawReply, IReadOnlyList<(string Tag, TranscriptLine Line)> targets)
    {
        if (string.IsNullOrWhiteSpace(rawReply)) return null;
        var jsonText = ExtractJsonObject(rawReply);
        if (jsonText == null) return null;

        JsonObject? root;
        try { root = JsonNode.Parse(jsonText) as JsonObject; }
        catch { return null; }
        if (root == null) return null;

        var editsNode = root["edits"] as JsonArray;
        if (editsNode == null) return null;

        var byTag = new Dictionary<string, TranscriptLine>(StringComparer.OrdinalIgnoreCase);
        foreach (var (tag, line) in targets) byTag[tag] = line;

        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        var accepted = new List<PolishEdit>();
        foreach (var item in editsNode)
        {
            if (item is not JsonObject obj) continue;
            var tag = ReadString(obj["id"])?.Trim();
            var text = ReadString(obj["text"])?.Trim();
            if (string.IsNullOrEmpty(tag) || string.IsNullOrEmpty(text)) continue;
            if (!byTag.TryGetValue(tag, out var line)) continue;
            if (!seenIds.Add(line.Id)) continue;

            // Normalize accidental line breaks or speaker prefix echoed by the model.
            text = text.Replace("\r\n", " ").Replace('\n', ' ').Trim();
            if (text.Length == 0 || string.Equals(text, line.Src, StringComparison.Ordinal)) continue;

            // Guard against runaway expansion or truncation (hallucinated rewriting).
            if (!WithinSafeLengthBounds(line.Src, text)) continue;

            accepted.Add(new PolishEdit(line.Id, tag, line.Src, text));
        }

        return accepted;
    }

    internal static bool WithinSafeLengthBounds(string before, string after)
    {
        var b = CountSubstantiveChars(before);
        var a = CountSubstantiveChars(after);
        if (a == 0) return false;
        if (b >= 8 && a > b * 1.85) return false;
        if (b >= 10 && a < b * 0.45) return false;
        return true;
    }

    private static int CountSubstantiveChars(string text)
    {
        var count = 0;
        foreach (var ch in text)
            if (char.IsLetterOrDigit(ch)) count++;
        return count;
    }

    /// Runs contextual polishing across the entire transcript via an AI runner (cloud API or local CLI),
    /// persisting each chunk incrementally and preserving each edited line's original `RawSrc`.
    public static async Task<PolishResult> PolishWithRunnerAsync(
        SessionStore store,
        string sessionId,
        Func<string, CancellationToken, Task<string>> runner,
        Glossary? glossary = null,
        int maxChunkChars = DefaultCloudChunkChars,
        Action<string>? onProgress = null,
        CancellationToken ct = default)
    {
        var snapshot = store.Get(sessionId);
        if (snapshot == null) return new PolishResult(false, 0, 0, 0, L.T("未找到该会议记录。"));
        if (snapshot.Lines.Count == 0) return new PolishResult(false, 0, 0, 0, L.T("该会议暂无逐字稿。"));

        var chunks = BuildChunks(snapshot, glossary, DefaultMaxLinesPerChunk, maxChunkChars);
        var totalEdited = 0;
        var failedChunks = 0;

        for (var i = 0; i < chunks.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var chunk = chunks[i];
            onProgress?.Invoke(chunks.Count == 1
                ? L.T("正在上下文精校逐字稿…")
                : L.F("正在精校第 {0}/{1} 段逐字稿…", chunk.Index, chunk.Total));

            string reply;
            try
            {
                reply = await runner(chunk.Prompt, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception e)
            {
                Log.Debug($"polish: chunk {chunk.Index}/{chunk.Total} runner failed ({e.GetType().Name})");
                if (chunks.Count == 1)
                    return new PolishResult(false, totalEdited, snapshot.Lines.Count, chunks.Count, L.F("逐字稿精校失败：{0}", e.Message));
                failedChunks++;
                continue;
            }

            var edits = ParseEdits(reply, chunk.Targets);
            if (edits == null)
            {
                Log.Debug($"polish: chunk {chunk.Index}/{chunk.Total} reply was not valid JSON ({reply.Length} chars)");
                failedChunks++;
                continue;
            }

            if (edits.Count > 0)
            {
                var editMap = edits.ToDictionary(e => e.LineId, e => e.After, StringComparer.Ordinal);
                var appliedInChunk = 0;
                store.Mutate(sessionId, s =>
                {
                    foreach (var line in s.Lines)
                    {
                        if (!editMap.TryGetValue(line.Id, out var revised)) continue;
                        if (string.Equals(line.Src, revised, StringComparison.Ordinal)) continue;
                        line.RawSrc ??= line.Src;
                        line.Src = revised;
                        appliedInChunk++;
                    }
                });
                totalEdited += appliedInChunk;
            }
        }

        if (failedChunks == chunks.Count)
            return new PolishResult(false, 0, snapshot.Lines.Count, chunks.Count, L.T("AI 返回的精校格式无法解析，请稍后重试。"));

        var msg = totalEdited > 0
            ? (failedChunks > 0
                ? L.F("精校完成：修正 {0} 句（其中 {1} 段跳过），可随时一键还原原文。", totalEdited, failedChunks)
                : L.F("精校完成：共修正 {0} 句，原识别文本已保留。", totalEdited))
            : L.T("精校完成：当前逐字稿未发现明显错字。");

        Log.Debug($"polish: session {sessionId} finished ({totalEdited}/{snapshot.Lines.Count} lines edited, {failedChunks} chunks skipped)");
        return new PolishResult(true, totalEdited, snapshot.Lines.Count, chunks.Count, msg);
    }

    /// Restores every AI-polished line in a session back to its original speech-recognition text.
    public static int RestoreOriginal(SessionStore store, string sessionId)
    {
        var restored = 0;
        store.Mutate(sessionId, s =>
        {
            foreach (var line in s.Lines)
            {
                if (line.RawSrc == null) continue;
                line.Src = line.RawSrc;
                line.RawSrc = null;
                restored++;
            }
        });
        if (restored > 0) Log.Debug($"polish: restored {restored} lines in session {sessionId}");
        return restored;
    }

    public static int PolishedLineCount(Session? session) =>
        session?.Lines.Count(l => l.RawSrc != null) ?? 0;

    private static string BuildGlossaryHint(Glossary? glossary, string? templateId)
    {
        if (glossary == null) return "";
        var terms = glossary.ActiveTerms(templateId);
        if (terms.Count == 0) return "";
        var sb = new StringBuilder();
        var cap = Math.Min(terms.Count, 120);
        for (var i = 0; i < cap; i++)
        {
            var t = terms[i];
            if (string.IsNullOrWhiteSpace(t.Text)) continue;
            var heard = t.Misheard.Where(h => !string.IsNullOrWhiteSpace(h)).Take(4).ToList();
            if (heard.Count > 0)
                sb.AppendLine($"- {t.Text}（常误识为：{string.Join(" / ", heard)}）");
            else if (!string.IsNullOrWhiteSpace(t.Note))
                sb.AppendLine($"- {t.Text}（{t.Note.Trim()}）");
            else
                sb.AppendLine($"- {t.Text}");
        }
        return sb.ToString();
    }

    private static string BuildUserNotesHint(Session session)
    {
        if (session.UserNotes is not { Count: > 0 }) return "";
        var sb = new StringBuilder();
        var idx = 0;
        foreach (var note in session.UserNotes)
        {
            if (string.IsNullOrWhiteSpace(note.Text)) continue;
            idx++;
            var clock = note.T is { } t ? $" [{TranscriptExport.Clock(t)}]" : "";
            sb.AppendLine($"- N{idx}{clock} {note.Text.Trim()}");
            if (idx >= 30) break;
        }
        return sb.ToString();
    }

    private static string? ExtractJsonObject(string raw)
    {
        var a = raw.IndexOf('{');
        var b = raw.LastIndexOf('}');
        if (a < 0 || b <= a) return null;
        return raw[a..(b + 1)];
    }

    private static string? ReadString(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
}
