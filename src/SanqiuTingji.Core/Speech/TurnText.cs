namespace SanqiuTingji.Speech;

/// A voice boundary fixes the audio timestamps. Assign the existing text to those
/// intervals independently, leaving only pieces with an uncertain edge to re-decode.
internal static class TurnText
{
    private const double MaxOffset = .30;

    public static Recognized?[] Align(Recognized whole, IReadOnlyList<int> cuts)
    {
        if (cuts.Count == 0) return [whole];
        var parts = new Recognized?[cuts.Count + 1];
        var tokens = whole.Tokens;
        var times = whole.Times;
        if (tokens == null || times == null || tokens.Length != times.Length || times.Length < 2) return parts;
        for (int i = 0; i < times.Length; i++)
            if (!float.IsFinite(times[i]) || times[i] < 0 || (i > 0 && times[i] < times[i - 1])) return parts;

        var original = whole.OriginalText ?? whole.Text;
        var decoded = whole.BeforeItn ?? original;
        var offsets = TokenOffsets(tokens, decoded);
        if (offsets == null) return parts;

        var edges = new (int Token, int Raw, int Text)?[parts.Length + 1];
        edges[0] = (0, 0, 0);
        edges[^1] = (tokens.Length, original.Length, whole.Text.Length);
        for (int k = 0; k < cuts.Count; k++)
        {
            var sec = cuts[k] / (double)Recognizer.SampleRate;
            // A cut before the first token leaves only the leading voice uncovered.
            // A gap may contain several cuts: assign the same text offset to each so
            // only the empty intervals need a fresh decode.
            if (sec < times[0] - MaxOffset)
            {
                edges[k + 1] = edges[0];
                continue;
            }
            if (sec > times[^1] + MaxOffset)
            {
                edges[k + 1] = edges[^1];
                continue;
            }
            var best = double.MaxValue;
            for (int i = 1; i < times.Length; i++)
            {
                var pos = offsets[i];
                if (pos == 0 || pos >= decoded.Length || times[i] <= times[i - 1]) continue;
                if (!char.IsLetterOrDigit(decoded[pos]) || InsideWord(decoded, pos)) continue;
                // Keep punctuation with the previous speaker. TurnFinder uses the midpoint
                // after a sentence end, otherwise a token's timestamp marks its onset.
                var mid = (times[i] + times[i - 1]) / 2d;
                var diff = Math.Abs(times[i] - sec);
                if (tokens[i - 1].Any(char.IsPunctuation))
                    diff = Math.Min(diff, Math.Abs(mid - sec));
                if (times[i - 1] + MaxOffset < sec && sec < times[i] - MaxOffset) diff = 0;
                if (diff > MaxOffset || diff >= best) continue;

                var raw = pos;
                if (whole.BeforeItn != null)
                {
                    var prefix = ChineseItn.Normalize(decoded[..pos]);
                    if (prefix + ChineseItn.Normalize(decoded[pos..]) != original) continue;
                    raw = prefix.Length;
                }
                var text = CorrectedOffset(whole, raw);
                if (text < 0 || text >= whole.Text.Length || InsideWord(whole.Text, text)) continue;
                best = diff;
                edges[k + 1] = (i, raw, text);
            }
        }

        for (int k = 0; k < parts.Length; k++)
        {
            if (edges[k] is not { } a || edges[k + 1] is not { } b || a.Text >= b.Text) continue;
            var raw = original[a.Raw..b.Raw].Trim();
            var text = whole.Text[a.Text..b.Text].Trim();
            if (!text.Any(char.IsLetterOrDigit) || !raw.Any(char.IsLetterOrDigit)) continue;
            var fixes = whole.Fixes?.Where(f => f.At >= a.Text && f.At < b.Text)
                .Select(f => f with { At = f.At - a.Text }).ToArray();
            var at = k == 0 ? 0 : cuts[k - 1] / (double)Recognizer.SampleRate;
            var relative = times[a.Token..b.Token];
            for (int i = 0; i < relative.Length; i++) relative[i] = (float)Math.Max(0, relative[i] - at);
            parts[k] = new Recognized(text, Languages.FromRecognizer(whole.RecognizerTag, text),
                tokens[a.Token..b.Token], relative, fixes is { Length: > 0 } ? fixes : null)
            {
                OriginalText = raw == text ? null : raw,
                RecognizerTag = whole.RecognizerTag
            };
        }
        return parts;
    }

    // SentencePiece uses a visible space marker. Match the complete decoder output
    // before trusting any token index; never split by proportion of audio duration.
    private static int[]? TokenOffsets(string[] tokens, string decoded)
    {
        var offsets = new int[tokens.Length];
        int pos = 0;
        for (int i = 0; i < tokens.Length; i++)
        {
            while (pos < decoded.Length && char.IsWhiteSpace(decoded[pos])) pos++;
            offsets[i] = pos;
            foreach (var ch in tokens[i])
            {
                if (ch == '▁' || char.IsWhiteSpace(ch)) continue;
                while (pos < decoded.Length && char.IsWhiteSpace(decoded[pos])) pos++;
                if (pos >= decoded.Length || decoded[pos++] != ch) return null;
            }
        }
        return pos == decoded.Length ? offsets : null;
    }

    private static bool InsideWord(string text, int at) => at > 0 && at < text.Length &&
        ((char.IsAsciiLetterOrDigit(text[at - 1]) && char.IsAsciiLetterOrDigit(text[at])) ||
         (at >= 2 && text[at - 1] is '.' or ',' && char.IsDigit(text[at - 2]) && char.IsDigit(text[at])));

    // TermFix.At indexes the corrected string. Never cut through a replacement
    // or run a context-sensitive glossary a second time on a shorter phrase.
    private static int CorrectedOffset(Recognized whole, int raw)
    {
        if (whole.Fixes == null) return whole.OriginalText == null ? raw : -1;
        var pos = raw;
        foreach (var f in whole.Fixes)
        {
            if (pos <= f.At) break;
            if (pos < f.At + f.From.Length) return -1;
            pos += f.To.Length - f.From.Length;
        }
        return pos;
    }
}
