using SherpaOnnx;

namespace SanqiuTingji.Speech;

/// `Tokens` and `Times`: each recognized piece (a character, a word part, punctuation) and when it
/// starts, in seconds from the clip's start, for cutting a clip at its sentence ends.
/// `Fixes`: what the user's glossary corrected in the text.
public sealed record Recognized(string Text, string Lang, string[]? Tokens = null, float[]? Times = null, IReadOnlyList<TermFix>? Fixes = null)
{
    // Not persisted. A meeting checks the actual tag and the text before glossary replacement;
    // neither a guessed language nor a spelling fix may hide evidence of another language.
    internal string? RecognizerTag { get; init; }
    internal string? OriginalText { get; init; }
    // Only kept for this decode when ITN changed the character offsets.
    internal string? BeforeItn { get; init; }
    private static readonly char[] Enders = ['。', '？', '！', '?', '!', '.'];
    private static readonly char[] TrailingClosers = ['”', '’', '」', '』', '）', ')', '"', '\'', '》', '】', ']'];

    /// Where each sentence ends, in seconds from the clip's start: half-way between a sentence-ending
    /// mark and the next piece (a turn usually changes there). Empty without timestamps.
    public List<double> SentenceEnds()
    {
        var ends = new List<double>();
        if (Tokens == null || Times == null || Tokens.Length != Times.Length) return ends;
        for (var i = 0; i + 1 < Tokens.Length; i++)
        {
            var t = Tokens[i].Trim();
            if (t.Length == 0 || t.IndexOfAny(Enders) < 0) continue;
            // The next piece that is a word, not more punctuation.
            var j = i + 1;
            while (j < Tokens.Length && Tokens[j].Trim().All(c => char.IsPunctuation(c) || char.IsWhiteSpace(c))) j++;
            if (j >= Tokens.Length) break;
            ends.Add((Times[i] + Times[j]) / 2);
        }
        return ends;
    }

    /// Splits an already-decoded utterance at sentence-end boundaries without running SenseVoice
    /// a second time. Returns null when any split point does not align with a sentence boundary
    /// (e.g. a mid-sentence interruption), so the caller can fall back to re-decoding.
    public List<Recognized>? TrySplitAtSentenceBoundaries(
        IReadOnlyList<double> splitSeconds,
        Func<string, (string Text, IReadOnlyList<TermFix> Fixes)>? fix = null)
    {
        if (splitSeconds.Count == 0) return [this];
        if (Tokens == null || Times == null || Tokens.Length != Times.Length) return null;

        var raw = OriginalText ?? Text;
        if (string.IsNullOrWhiteSpace(raw)) return null;

        // Collect all sentence-end boundaries in token space along with cumulative ender counts.
        var boundaries = new List<(double MidTime, int NextTokenIndex, int MarksBefore)>();
        var marks = 0;
        for (var i = 0; i < Tokens.Length; i++)
        {
            var t = Tokens[i].Trim();
            if (t.Length == 0 || t.IndexOfAny(Enders) < 0) continue;
            marks += t.Count(c => Enders.Contains(c));
            var j = i + 1;
            while (j < Tokens.Length && Tokens[j].Trim().All(c => char.IsPunctuation(c) || char.IsWhiteSpace(c)))
            {
                marks += Tokens[j].Count(c => Enders.Contains(c));
                j++;
            }
            if (j < Tokens.Length)
                boundaries.Add(((Times[i] + Times[j]) / 2.0, j, marks));
            i = j - 1;
        }
        if (boundaries.Count < splitSeconds.Count) return null;

        // Every requested split must snap closely onto a sentence boundary; otherwise let caller re-decode.
        const double toleranceSeconds = 0.15;
        var chosen = new List<(int NextTokenIndex, int MarksBefore, double SplitTime)>(splitSeconds.Count);
        var searchFrom = 0;
        foreach (var sec in splitSeconds)
        {
            var bestIdx = -1;
            var bestDiff = double.MaxValue;
            for (var b = searchFrom; b < boundaries.Count; b++)
            {
                var diff = Math.Abs(boundaries[b].MidTime - sec);
                if (diff < bestDiff)
                {
                    bestDiff = diff;
                    bestIdx = b;
                }
            }
            if (bestIdx < 0 || bestDiff > toleranceSeconds) return null;
            chosen.Add((boundaries[bestIdx].NextTokenIndex, boundaries[bestIdx].MarksBefore, sec));
            searchFrom = bestIdx + 1;
        }

        // Map token-space ender counts to exact character offsets in `raw` (avoiding SentencePiece artifacts).
        var charSplits = new List<int>(chosen.Count);
        var seenMarks = 0;
        var targetIdx = 0;
        for (var k = 0; k < raw.Length && targetIdx < chosen.Count; k++)
        {
            if (!Enders.Contains(raw[k])) continue;
            seenMarks++;
            if (seenMarks != chosen[targetIdx].MarksBefore) continue;
            var cutPos = k + 1;
            while (cutPos < raw.Length && (TrailingClosers.Contains(raw[cutPos]) || char.IsWhiteSpace(raw[cutPos])))
                cutPos++;
            charSplits.Add(cutPos);
            targetIdx++;
        }
        if (charSplits.Count != chosen.Count) return null;

        var pieces = new List<Recognized>(chosen.Count + 1);
        var prevChar = 0;
        var prevTok = 0;
        var prevTime = 0.0;
        for (var p = 0; p <= chosen.Count; p++)
        {
            var endChar = p < chosen.Count ? charSplits[p] : raw.Length;
            var endTok = p < chosen.Count ? chosen[p].NextTokenIndex : Tokens.Length;
            var segRaw = raw[prevChar..endChar].Trim();
            var segText = segRaw;
            IReadOnlyList<TermFix>? segFixes = null;
            if (fix != null && segText.Length > 0)
            {
                try { (segText, segFixes) = fix(segText); }
                catch (Exception e) { Log.Debug($"glossary: fix failed {e.Message}"); }
            }
            var tokLen = Math.Max(0, endTok - prevTok);
            var segTokens = new string[tokLen];
            var segTimes = new float[tokLen];
            for (var i = 0; i < tokLen; i++)
            {
                segTokens[i] = Tokens[prevTok + i];
                segTimes[i] = Math.Max(0f, Times[prevTok + i] - (float)prevTime);
            }
            pieces.Add(new Recognized(
                segText,
                Languages.FromRecognizer(RecognizerTag, segText),
                segTokens,
                segTimes,
                segFixes is { Count: > 0 } ? segFixes : null)
            {
                RecognizerTag = RecognizerTag,
                OriginalText = segText == segRaw ? null : segRaw,
            });
            prevChar = endChar;
            prevTok = endTok;
            if (p < chosen.Count) prevTime = chosen[p].SplitTime;
        }
        return pieces;
    }
}

/// SenseVoice through sherpa-onnx: one model for Chinese, English, Japanese, Korean and Cantonese,
/// with the spoken language in the result. Not streaming, but a 10 s clip decodes in ~0.1–0.5 s on a
/// desktop CPU, so partial text is just the clip so far decoded again. Thread-safe (one decode or
/// batch at a time); listening, imports, and speak-back share it.
public sealed class Recognizer : IDisposable
{
    public const int SampleRate = 16000;
    public const int DefaultBatchSize = 6;
    public static int DefaultThreads => Math.Clamp(Environment.ProcessorCount / 2, 4, 8);

    private readonly ModelStore models;
    private readonly int numThreads;
    private readonly object gate = new();
    private OfflineRecognizer? recognizer;
    private string language;
    private bool disposed;

    public string Language => language;
    public bool IsLoaded { get { lock (gate) return recognizer != null; } }

    public Recognizer(ModelStore models, int? threads = null, string? language = null, bool eagerLoad = true)
    {
        this.models = models;
        numThreads = threads is > 0 ? threads.Value : DefaultThreads;
        this.language = NormalizeLanguage(language);
        if (eagerLoad) recognizer = Build(this.models, numThreads, this.language);
    }

    private OfflineRecognizer EnsureLoadedLocked()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (recognizer != null) return recognizer;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        recognizer = Build(models, numThreads, language);
        Log.Debug($"recognizer: loaded ({language}) in {watch.ElapsedMilliseconds} ms");
        return recognizer;
    }

    /// Ensures the native ONNX recognizer is resident before live listening or file import starts.
    public void WarmUp()
    {
        lock (gate) _ = EnsureLoadedLocked();
    }

    /// Releases the native ONNX recognizer when idle without permanently disposing this wrapper.
    /// Returns true if a resident engine was unloaded; false if already unloaded or currently decoding.
    public bool TryUnload()
    {
        if (!Monitor.TryEnter(gate, 0)) return false;
        try
        {
            if (disposed || recognizer == null) return false;
            var old = recognizer;
            recognizer = null;
            old.Dispose();
            Log.Debug("recognizer: unloaded while idle");
            return true;
        }
        finally
        {
            Monitor.Exit(gate);
        }
    }

    public static string NormalizeLanguage(string? code) => code?.Trim().ToLowerInvariant() switch
    {
        "zh" or "zh-cn" or "zh-hans" => "zh",
        "en" or "en-us" or "en-gb" => "en",
        "yue" => "yue",
        "ja" => "ja",
        "ko" => "ko",
        _ => "auto",
    };

    private static OfflineRecognizer Build(ModelStore models, int numThreads, string lang)
    {
        var config = new OfflineRecognizerConfig();
        config.FeatConfig.SampleRate = SampleRate;
        config.FeatConfig.FeatureDim = 80;
        config.ModelConfig.SenseVoice.Model = models.SenseVoiceModel;
        config.ModelConfig.SenseVoice.Language = lang;
        config.ModelConfig.SenseVoice.UseInverseTextNormalization = 1;
        config.ModelConfig.Tokens = models.SenseVoiceTokens;
        config.ModelConfig.NumThreads = numThreads;
        config.ModelConfig.Provider = "cpu";
        config.ModelConfig.Debug = 0;
        config.DecodingMethod = "greedy_search";
        return new OfflineRecognizer(config);
    }

    /// Updates the SenseVoice language hint at runtime. If the native engine is currently unloaded,
    /// the new language takes effect on the next decode without forcing an immediate load into RAM.
    public void SetLanguage(string? nextLanguage)
    {
        var normalized = NormalizeLanguage(nextLanguage);
        lock (gate)
        {
            if (disposed || normalized == language) return;
            if (recognizer != null)
            {
                var next = Build(models, numThreads, normalized);
                var old = recognizer;
                recognizer = next;
                old.Dispose();
            }
            language = normalized;
            Log.Debug($"recognizer: language hint set to {language}");
        }
    }

    /// The user's glossary (Glossary.Fix): every text recognized — the meeting, imported media, my
    /// interpreted words, the after-meeting check — comes out with its spellings.
    public Func<string, (string Text, IReadOnlyList<TermFix> Fixes)>? Fix { get; set; }

    public Recognized Recognize(float[] samples)
    {
        // Digital silence (a muted microphone, a gap filled on the PC's side) or a sliver of audio:
        // nothing to hear, and the decoder divides by zero on it.
        if (!HasSpeechEnergy(samples)) return new Recognized("", "");
        lock (gate)
        {
            var engine = EnsureLoadedLocked();
            using var stream = engine.CreateStream();
            stream.AcceptWaveform(SampleRate, samples);
            engine.Decode(stream);
            return BuildResult(stream.Result);
        }
    }

    /// Decodes multiple offline clips in bounded ONNX Runtime batches (`OfflineRecognizer.Decode(streams)`),
    /// improving CPU cache / SIMD utilization on file imports without duplicating model memory.
    public List<Recognized> RecognizeBatch(IReadOnlyList<float[]> clips, int maxBatchSize = DefaultBatchSize)
    {
        var results = new Recognized[clips.Count];
        for (var i = 0; i < clips.Count; i++) results[i] = new Recognized("", "");
        if (clips.Count == 0) return [.. results];
        if (clips.Count == 1)
        {
            results[0] = Recognize(clips[0]);
            return [.. results];
        }

        var batchCap = Math.Clamp(maxBatchSize, 1, 16);
        var validIndices = new List<int>(clips.Count);
        for (var i = 0; i < clips.Count; i++)
            if (HasSpeechEnergy(clips[i])) validIndices.Add(i);

        for (var offset = 0; offset < validIndices.Count; offset += batchCap)
        {
            var count = Math.Min(batchCap, validIndices.Count - offset);
            lock (gate)
            {
                var engine = EnsureLoadedLocked();
                var streams = new List<OfflineStream>(count);
                try
                {
                    for (var k = 0; k < count; k++)
                    {
                        var stream = engine.CreateStream();
                        stream.AcceptWaveform(SampleRate, clips[validIndices[offset + k]]);
                        streams.Add(stream);
                    }
                    engine.Decode(streams);
                    for (var k = 0; k < count; k++)
                        results[validIndices[offset + k]] = BuildResult(streams[k].Result);
                }
                finally
                {
                    foreach (var s in streams) s.Dispose();
                }
            }
        }
        return [.. results];
    }

    private static bool HasSpeechEnergy(float[] samples)
    {
        if (samples.Length < SampleRate / 10) return false;
        for (var i = 0; i < samples.Length; i++)
            if (Math.Abs(samples[i]) > 1e-5f) return true;
        return false;
    }

    private Recognized BuildResult(OfflineRecognizerResult r)
    {
        var decoded = r.Text.Trim();
        var original = ChineseItn.Normalize(decoded);
        var text = original;
        IReadOnlyList<TermFix>? fixes = null;
        if (Fix != null && text.Length > 0)
        {
            try { (text, fixes) = Fix(text); }
            catch (Exception e) { Log.Debug($"glossary: fix failed {e.Message}"); }
        }
        var tag = LangTag(r);
        return new Recognized(text, Languages.FromRecognizer(tag, text), r.Tokens, r.Timestamps, fixes is { Count: > 0 } ? fixes : null)
        { RecognizerTag = tag, OriginalText = text == original ? null : original, BeforeItn = decoded == original ? null : decoded };
    }

    /// The result's language tag ("<|zh|>"), on sherpa-onnx versions that report it.
    private static string? LangTag(OfflineRecognizerResult r) =>
        r.GetType().GetProperty("Lang")?.GetValue(r) as string ?? r.GetType().GetField("Lang")?.GetValue(r) as string;

    // A decode still running on a listening thread finishes first: freeing the model under it crashes.
    public void Dispose()
    {
        lock (gate)
        {
            disposed = true;
            recognizer?.Dispose();
            recognizer = null;
        }
    }
}
