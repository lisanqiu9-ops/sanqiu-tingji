using System.Text.Json.Nodes;
using SanqiuTingji.Speech;
using SherpaOnnx;

namespace SanqiuTingji;

// Telling the other side's voices apart (发言人 1、发言人 2…). Each heard line's audio becomes a
// voiceprint (3D-Speaker CAM++, Chinese, through sherpa-onnx), voiceprints are grouped as they
// arrive, and a voice is numbered once it has a couple of lines. The online rules follow Cicada's
// SpeakerID.swift; the model and threshold were chosen with `sanqiu-cli speakers` on a two-host
// Chinese interview and a two-voice dialogue.

/// A name the AI found for a voice, and the line it is based on ("00:06 “Sure, Emma…”").
public sealed record VoiceGuess(string Name, string Evidence);

/// Voiceprints: unit length. Supports transparent lazy reload after idle unload.
public sealed class Voiceprints : IDisposable
{
    public const double MinSeconds = 0.5;
    /// Longer lines are cut: 20 s is plenty to know a voice and bounds the work.
    public const double MaxSeconds = 20;
    private readonly ModelStore models;
    private SpeakerEmbeddingExtractor? extractor;
    private readonly object gate = new();
    private bool disposed;

    public bool IsLoaded { get { lock (gate) return extractor != null; } }

    public Voiceprints(ModelStore models, bool eagerLoad = true)
    {
        this.models = models;
        if (eagerLoad) extractor = Build(models);
    }

    private static SpeakerEmbeddingExtractor Build(ModelStore models)
    {
        var config = new SpeakerEmbeddingExtractorConfig { Model = models.Speaker, NumThreads = 4, Provider = "cpu", Debug = 0 };
        return new SpeakerEmbeddingExtractor(config);
    }

    private SpeakerEmbeddingExtractor EnsureLoadedLocked()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (extractor != null) return extractor;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        extractor = Build(models);
        Log.Debug($"voiceprints: loaded in {watch.ElapsedMilliseconds} ms");
        return extractor;
    }

    /// Releases the native CAM++ extractor while idle without permanently disposing this wrapper.
    public bool TryUnload()
    {
        if (!Monitor.TryEnter(gate, 0)) return false;
        try
        {
            if (disposed || extractor == null) return false;
            var old = extractor;
            extractor = null;
            old.Dispose();
            Log.Debug("voiceprints: unloaded while idle");
            return true;
        }
        finally
        {
            Monitor.Exit(gate);
        }
    }

    public float[]? Embed(float[] samples)
    {
        if (samples.Length < MinSeconds * Recognizer.SampleRate) return null;
        var max = (int)(MaxSeconds * Recognizer.SampleRate);
        var clip = samples.Length > max ? samples[..max] : samples;
        lock (gate)
        {
            var engine = EnsureLoadedLocked();
            using var stream = engine.CreateStream();
            stream.AcceptWaveform(Recognizer.SampleRate, clip);
            stream.InputFinished();
            if (!engine.IsReady(stream)) return null;
            var v = engine.Compute(stream);
            double norm = 0;
            foreach (var x in v) norm += x * x;
            if (norm <= 0) return null;
            var n = (float)Math.Sqrt(norm);
            for (var i = 0; i < v.Length; i++) v[i] /= n;
            return v;
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            disposed = true;
            extractor?.Dispose();
            extractor = null;
        }
    }
}

/// Groups voiceprints as lines arrive, never revising a line already labelled. A line joins the
/// closest voice when similar enough; a long line unlike every voice starts a new one; anything else
/// stays unlabelled (对方).
public sealed class VoiceClusterer
{
    public const double NewSeconds = 2.0;
    /// For CAM++: one voice scores ~0.6–0.85 against itself, two voices ~0.3; at 0.5 the interview's
    /// guest stayed merged with the host, at 0.55 the switch fell where the words say it does.
    public const float Join = 0.55f;
    public const float StartNew = 0.55f;

    /// A stray voice: this few lines at most…
    public const int StrayLines = 3;
    /// …and none for this many lines since. A real newcomer keeps talking and outgrows it.
    public const int StrayQuiet = 10;
    /// How alike a stray voice's centre must be to a main voice to be folded into it. Centres of
    /// two real people come out 0.5–0.6 too (averaging pulls them together), which is why only stray
    /// voices are ever merged, never two main ones.
    public const float MergeAt = 0.55f;

    private readonly float mergeAt;

    /// `mergeAt`: tests use a lower value to exercise folding with exact vectors.
    public VoiceClusterer(float mergeAt = MergeAt) => this.mergeAt = mergeAt;

    public List<float[]> Sums { get; } = [];
    private readonly List<int> counts = [];
    private readonly List<int> lastLine = [];
    private int lineNo;

    /// The user said two voices are one: later lines like either go to `into`.
    public void Merge(int from, int into)
    {
        if (from == into || from < 0 || into < 0 || from >= Sums.Count || into >= Sums.Count) return;
        for (var i = 0; i < Sums[into].Length; i++) Sums[into][i] += Sums[from][i];
        Sums[from] = new float[Sums[from].Length];   // never the closest again
        counts[into] += counts[from];
        counts[from] = 0;
    }

    /// Stray voices (a few lines, then silence) folded into the main voice they sound like; each
    /// (from, into) pair, for relabelling the lines already shown. Run after each line.
    public List<(int From, int Into)> FoldStrays()
    {
        var merged = new List<(int, int)>();
        for (var s = 0; s < Sums.Count; s++)
        {
            if (counts[s] == 0 || counts[s] > StrayLines || lineNo - lastLine[s] < StrayQuiet) continue;
            int best = -1;
            float bestSim = -1;
            for (var m = 0; m < Sums.Count; m++)
            {
                if (m == s || counts[m] <= StrayLines) continue;
                var sim = Cosine(Sums[s], Sums[m]);
                if (sim > bestSim) { bestSim = sim; best = m; }
            }
            if (best < 0 || bestSim < mergeAt) continue;
            Merge(s, best);
            merged.Add((s, best));
        }
        return merged;
    }

    private static float Cosine(float[] a, float[] b)
    {
        float dot = 0, na = 0, nb = 0;
        for (var k = 0; k < a.Length; k++)
        {
            dot += a[k] * b[k];
            na += a[k] * a[k];
            nb += b[k] * b[k];
        }
        return dot / Math.Max(MathF.Sqrt(na) * MathF.Sqrt(nb), float.Epsilon);
    }

    /// The known voice `v` clearly sounds like, without counting it: one with a few lines behind it,
    /// at least `minSim` alike, and `margin` ahead of the next best. Null while unsure.
    public int? Nearest(float[] v, float minSim, float margin)
    {
        int best = -1;
        float bestSim = -1, second = -1;
        for (var i = 0; i < Sums.Count; i++)
        {
            if (counts[i] < 3) continue;
            var sim = Cosine(v, Sums[i]);
            if (sim > bestSim) { second = bestSim; bestSim = sim; best = i; }
            else if (sim > second) second = sim;
        }
        return best >= 0 && bestSim >= minSim && bestSim - second >= margin ? best : null;
    }

    /// Voices with enough lines to compare against.
    public int Known => counts.Count(c => c >= 3);

    public int? Label(float[] v, double seconds)
    {
        lineNo++;
        int best = -1;
        float bestSim = -1;
        for (var i = 0; i < Sums.Count; i++)
        {
            var s = Sums[i];
            float dot = 0, sq = 0;
            for (var k = 0; k < v.Length; k++)
            {
                dot += v[k] * s[k];
                sq += s[k] * s[k];
            }
            var sim = dot / Math.Max(MathF.Sqrt(sq), float.Epsilon);
            if (sim > bestSim) { bestSim = sim; best = i; }
        }
        if (best >= 0 && bestSim >= Join)
        {
            for (var k = 0; k < v.Length; k++) Sums[best][k] += v[k];
            counts[best]++;
            lastLine[best] = lineNo;
            return best;
        }
        if (seconds >= NewSeconds && (Sums.Count == 0 || bestSim < StartNew))
        {
            Sums.Add((float[])v.Clone());
            counts.Add(1);
            lastLine.Add(lineNo);
            return Sums.Count - 1;
        }
        return null;
    }
}

/// Where the speaker changes inside one stretch of speech. Quick exchanges with no pause between
/// them come out of the VAD as one long line holding both people; its single voiceprint is a blend
/// that matches neither, so a whole interview could land on one voice. Long lines are scanned with
/// short windows instead: where the voice on the left stops matching the voice on the right, the
/// line is cut there, and each part is recognized and labelled on its own.
public static class TurnSplitter
{
    /// Shorter lines are left whole: one person, or too little to tell.
    public const double MinLine = 4.0;
    public const double Window = 2.0;
    public const double Hop = 0.5;
    /// Neither side of a cut may be shorter than this.
    public const double MinPiece = 1.5;
    /// Adjacent 2 s windows of one CAM++ voice score ~0.6–0.8; across a change of speaker, ~0.1–0.35.
    public const float ChangeBelow = 0.4f;

    /// Sample offsets in `samples` where another person starts talking, in order.
    public static List<int> Points(float[] samples, Func<float[], float[]?> embed, float changeBelow = ChangeBelow, double window = Window)
    {
        var points = new List<int>();
        Find(samples, 0, samples.Length, embed, changeBelow, window, points);
        points.Sort();
        return points;
    }

    private static void Find(float[] s, int from, int to, Func<float[], float[]?> embed, float below, double window, List<int> points)
    {
        var rate = Recognizer.SampleRate;
        if (to - from < MinLine * rate) return;
        int w = (int)(window * rate), hop = (int)(Hop * rate), minPiece = (int)(MinPiece * rate);
        var starts = new List<int>();
        for (var st = from; st + w <= to; st += hop) starts.Add(st);
        var embs = starts.Select(st => embed(s[st..(st + w)])).ToArray();
        var step = w / hop;   // the window right after window i, not overlapping it
        int best = -1;
        var bestSim = float.MaxValue;
        for (var i = 0; i + step < starts.Count; i++)
        {
            var cut = starts[i] + w;
            if (cut - from < minPiece || to - cut < minPiece) continue;
            if (embs[i] is not { } a || embs[i + step] is not { } b) continue;
            float dot = 0;
            for (var k = 0; k < a.Length; k++) dot += a[k] * b[k];
            if (dot < bestSim) { bestSim = dot; best = cut; }
        }
        if (best < 0 || bestSim >= below) return;
        points.Add(best);
        Find(s, from, best, embed, below, window, points);
        Find(s, best, to, embed, below, window, points);
    }
}

/// Where the speaker changes inside one stretch of speech, using three things at once:
/// 1. Sentence ends: a reply almost always starts after one ("…第二次了。没错呀"), so the clip is first
///    cut into sentences by the recognizer's punctuation and timestamps.
/// 2. Known voices: once the meeting has its voices, each sentence (or short window) is matched to
///    the voice it sounds like, instead of only comparing it with its neighbour.
/// 3. Long stretches with no sentence end: 1.5 s windows matched to known voices, where a voice must
///    hold for 1.5 s to count (a stray window doesn't flip it); with no known voices yet, the
///    neighbour comparison of TurnSplitter.
public sealed class TurnFinder(Func<float[], float[]?> embed, Func<float[], float, float, int?> nearest)
{
    /// A sentence shorter than this is judged with its neighbour, not alone.
    public const double MinSentence = 0.7;
    /// Sentences without a known voice: cut when this unlike each other.
    public const float SentencesDiffer = 0.4f;
    public const double Window = 1.5;
    public const double Hop = 0.5;
    /// Known voices are checked window by window in any part at least this long…
    public const double MinPart = 2.5;
    /// …and a voice counts once it holds this long (a reply cutting in is often just a second).
    public const double Hold = 1.0;
    public const double MinPiece = 1.0;
    /// A cut this close to a sentence end moves onto it, so words aren't split.
    public const double Snap = 0.8;
    /// How sure a match to a known voice must be: whole sentences, then short windows.
    public const float SentenceSim = 0.5f, SentenceMargin = 0.05f;
    public const float WindowSim = 0.45f, WindowMargin = 0.08f;

    private const int Rate = Recognizer.SampleRate;

    /// Sample offsets where another person starts talking, along with any precomputed voiceprint
    /// for each resulting piece so the caller can label voices without re-running CAM++.
    public sealed record TurnResult(List<int> Cuts, List<float[]?> PiecePrints);

    /// Similarity threshold for the 2-3 anchor probes inside a stretch: one CAM++ voice across
    /// 1.5 s windows typically scores 0.65-0.88, while a speaker change drops below ~0.35.
    public const float AnchorConsistent = 0.62f;

    /// Sample offsets where another person starts talking. `sentenceEnds`: seconds into the clip.
    public List<int> Points(float[] samples, IReadOnlyList<double> sentenceEnds) =>
        Find(samples, sentenceEnds).Cuts;

    /// Finds speaker-change offsets and returns reusable per-piece voiceprints (null when not computed).
    public TurnResult Find(float[] samples, IReadOnlyList<double> sentenceEnds)
    {
        var cache = new Dictionary<(int Start, int Length), float[]?>();
        float[]? EmbedSlice(int start, int length)
        {
            var key = (start, length);
            if (cache.TryGetValue(key, out var hit)) return hit;
            var v = embed(samples[start..(start + length)]);
            cache[key] = v;
            return v;
        }

        // 1–2: sentence by sentence.
        var edges = new List<int> { 0 };
        foreach (var e in sentenceEnds)
        {
            var at = (int)(e * Rate);
            if (at - edges[^1] >= MinSentence * Rate && samples.Length - at >= MinSentence * Rate) edges.Add(at);
        }
        edges.Add(samples.Length);
        var cuts = new List<int>();
        if (edges.Count > 2)
        {
            var prints = new float[]?[edges.Count - 1];
            var voices = new int?[edges.Count - 1];
            for (var i = 0; i + 1 < edges.Count; i++)
            {
                prints[i] = EmbedSlice(edges[i], edges[i + 1] - edges[i]);
                voices[i] = prints[i] is { } p ? nearest(p, SentenceSim, SentenceMargin) : null;
            }
            for (var i = 0; i + 1 < prints.Length; i++)
            {
                bool change;
                if (voices[i] is { } a && voices[i + 1] is { } b) change = a != b;
                else if (prints[i] is { } x && prints[i + 1] is { } y) change = Dot(x, y) < SentencesDiffer;
                else change = false;
                if (change) cuts.Add(edges[i + 1]);
            }
        }

        // 3: inside each part, check 2–3 anchor windows (start / [middle] / end) first.
        // For single-speaker stretches (the common case), this avoids running 6–18 sliding-window
        // CAM++ inferences and reuses the averaged anchor voiceprint directly for speaker tagging.
        var bounds = new List<int> { 0 };
        bounds.AddRange(cuts);
        bounds.Add(samples.Length);
        var all = new List<int>(cuts);
        var ends = sentenceEnds.Select(e => (int)(e * Rate)).ToList();
        var probePrints = new Dictionary<(int From, int To), float[]?>();

        for (var i = 0; i + 1 < bounds.Count; i++)
        {
            int from = bounds[i], to = bounds[i + 1];
            if (to - from < MinPart * Rate) continue;

            if (TryConfirmSingleSpeaker(from, to, EmbedSlice, out var avgPrint))
            {
                probePrints[(from, to)] = avgPrint;
                continue;
            }

            var inner = ByVoices(from, to, EmbedSlice);
            if (inner == null)
            {
                if (to - from < TurnSplitter.MinLine * Rate) continue;
                inner = TurnSplitter.Points(samples[from..to], embed).Select(p => p + from).ToList();
            }
            foreach (var cut in inner)
            {
                // Onto a nearby sentence end, if one is close and inside this part.
                var near = ends.Where(e => e > from + MinPiece * Rate && e < to - MinPiece * Rate)
                               .OrderBy(e => Math.Abs(e - cut)).FirstOrDefault(-1);
                all.Add(near >= 0 && Math.Abs(near - cut) <= Snap * Rate ? near : cut);
            }
        }
        all = all.Distinct().ToList();
        all.Sort();

        // Collect reusable voiceprints for every resulting piece.
        var finalEdges = new List<int>(all.Count + 2) { 0 };
        finalEdges.AddRange(all);
        finalEdges.Add(samples.Length);
        var piecePrints = new List<float[]?>(finalEdges.Count - 1);
        for (var i = 0; i + 1 < finalEdges.Count; i++)
        {
            int from = finalEdges[i], to = finalEdges[i + 1];
            if (cache.TryGetValue((from, to - from), out var exact) && exact != null)
                piecePrints.Add(exact);
            else if (probePrints.TryGetValue((from, to), out var probed) && probed != null)
                piecePrints.Add(probed);
            else
                piecePrints.Add(null);
        }
        return new TurnResult(all, piecePrints);
    }

    /// Fast single-speaker confirmation for stretches < 5 s: when the whole clip's voiceprint
    /// already strongly matches one known voice (not diluted by a second speaker), 1 embed suffices.
    public const float WholeConfirmSim = 0.68f;
    public const float WholeConfirmMargin = 0.15f;
    public const double WholeConfirmMaxSeconds = 5.0;

    private bool TryConfirmSingleSpeaker(int from, int to, Func<int, int, float[]?> embedSlice, out float[]? averaged)
    {
        averaged = null;
        int w = (int)(Window * Rate);
        int len = to - from;
        if (len < w) return false;

        // For short stretches (< 5 s), try one whole-stretch embed first: if it confidently matches
        // a known voice, a second speaker could not have diluted it — reuse this single embed for tagging.
        if (len < (int)(WholeConfirmMaxSeconds * Rate))
        {
            var whole = embedSlice(from, len);
            if (whole != null && nearest(whole, WholeConfirmSim, WholeConfirmMargin) is not null)
            {
                averaged = whole;
                return true;
            }
        }

        var starts = len >= (int)(6.0 * Rate)
            ? new[] { from, from + (len - w) / 2, to - w }
            : new[] { from, to - w };

        var prints = new float[starts.Length][];
        var voices = new int?[starts.Length];
        for (var i = 0; i < starts.Length; i++)
        {
            var p = embedSlice(starts[i], w);
            if (p == null) return false;
            prints[i] = p;
            voices[i] = nearest(p, WindowSim, WindowMargin);
        }

        // If any two anchors match different known voices, a turn occurred: run the full scan.
        int? firstKnown = null;
        var allMatchSameKnown = true;
        foreach (var v in voices)
        {
            if (v is { } id)
            {
                firstKnown ??= id;
                if (id != firstKnown) return false;
            }
            else
            {
                allMatchSameKnown = false;
            }
        }

        if (!allMatchSameKnown)
        {
            // Without full known-voice consensus, require every pair of anchors to stay highly similar.
            for (var i = 0; i < prints.Length; i++)
                for (var j = i + 1; j < prints.Length; j++)
                    if (Dot(prints[i], prints[j]) < AnchorConsistent) return false;
        }

        averaged = AverageNormalized(prints);
        return true;
    }

    private static float[]? AverageNormalized(float[][] prints)
    {
        if (prints.Length == 0) return null;
        var dim = prints[0].Length;
        var avg = new float[dim];
        foreach (var p in prints)
        {
            if (p.Length != dim) return prints[0];
            for (var k = 0; k < dim; k++) avg[k] += p[k];
        }
        double norm = 0;
        for (var k = 0; k < dim; k++) norm += avg[k] * avg[k];
        if (norm <= 0) return prints[0];
        var inv = (float)(1.0 / Math.Sqrt(norm));
        for (var k = 0; k < dim; k++) avg[k] *= inv;
        return avg;
    }

    /// Windows matched to known voices; null when no window could be matched (no voices known yet).
    private List<int>? ByVoices(int from, int to, Func<int, int, float[]?> embedSlice)
    {
        int w = (int)(Window * Rate), hop = (int)(Hop * Rate), hold = (int)(Hold * Rate);
        var runs = new List<(int Voice, int Start, int End)>();   // sample range each run covers
        var anyKnown = false;
        for (var st = from; st + w <= to; st += hop)
        {
            if (embedSlice(st, w) is not { } p || nearest(p, WindowSim, WindowMargin) is not { } v) continue;
            anyKnown = true;
            if (runs.Count > 0 && runs[^1].Voice == v) runs[^1] = (v, runs[^1].Start, st + w);
            else runs.Add((v, st, st + w));
        }
        if (!anyKnown) return null;
        // A voice that doesn't hold for long enough is noise: it joins the run before it.
        for (var i = runs.Count - 1; i >= 0 && runs.Count > 1; i--)
        {
            if (runs[i].End - runs[i].Start >= hold) continue;
            var j = i > 0 ? i - 1 : i + 1;
            runs[j] = (runs[j].Voice, Math.Min(runs[i].Start, runs[j].Start), Math.Max(runs[i].End, runs[j].End));
            runs.RemoveAt(i);
        }
        for (var i = runs.Count - 1; i > 0; i--)
            if (runs[i].Voice == runs[i - 1].Voice)
            {
                runs[i - 1] = (runs[i].Voice, runs[i - 1].Start, runs[i].End);
                runs.RemoveAt(i);
            }
        var points = new List<int>();
        int minPiece = (int)(MinPiece * Rate);
        for (var i = 1; i < runs.Count; i++)
        {
            // The windows overlap: the change is in the middle of where the two runs meet.
            var cut = (runs[i - 1].End + runs[i].Start) / 2;
            if (cut - from >= minPiece && to - cut >= minPiece) points.Add(cut);
        }
        return points;
    }

    private static float Dot(float[] a, float[] b)
    {
        float d = 0;
        for (var k = 0; k < a.Length; k++) d += a[k] * b[k];
        return d;
    }
}

/// Runs voiceprints and hands back a voice per line, for one meeting at a time.
public sealed class SpeakerTagger(Func<Voiceprints?> model)
{
    private VoiceClusterer clusterer = new();
    private readonly object gate = new();

    /// A stray voice was folded into a main one: lines with `from` now belong to `into`.
    public event Action<int, int>? Merged;

    /// A new meeting: forget the voices of the last one.
    public void Reset()
    {
        lock (gate) clusterer = new VoiceClusterer();
    }

    public void Merge(int from, int into)
    {
        lock (gate) clusterer.Merge(from, into);
    }

    /// Which known voice a stretch of audio sounds like, without counting it (for finding where the
    /// speaker changes inside a line). Null with fewer than two known voices or when unsure.
    public int? Nearest(float[] voiceprint, float minSim, float margin)
    {
        lock (gate) return clusterer.Known >= 2 ? clusterer.Nearest(voiceprint, minSim, margin) : null;
    }

    /// The voice of a line; nil when unsure. It counts towards that voice.
    public int? Voice(float[] samples) => Voice(samples, null);

    /// Labels a line's voice, reusing a precomputed CAM++ voiceprint when available.
    public int? Voice(float[] samples, float[]? precomputedVoiceprint)
    {
        float[]? v = precomputedVoiceprint;
        if (v == null)
        {
            var m = model();
            if (m == null) return null;
            try { v = m.Embed(samples); }
            catch (Exception e)
            {
                Log.Debug($"voiceprint failed: {e.Message}");
                return null;
            }
        }
        if (v == null) return null;
        int? voice;
        List<(int From, int Into)> merged;
        lock (gate)
        {
            voice = clusterer.Label(v, samples.Length / (double)Recognizer.SampleRate);
            merged = clusterer.FoldStrays();
        }
        foreach (var (from, into) in merged)
        {
            Log.Debug($"speakers: stray voice {from} folded into {into}");
            Merged?.Invoke(from, into);
        }
        return voice;
    }
}

/// What the transcript shows for the other side's lines. A voice gets a number once it has
/// `ShownAfter` substantive lines, even when it is the only one: people want to see the feature at
/// work from the first minute (Cicada waits for five lines and two voices; that read as "not
/// working" here). A stray voice from one short noise never reaches two real lines.
/// Numbers follow the order voices reached `ShownAfter` lines, so a number never moves once shown.
public static class SpeakerLabels
{
    public const int ShownAfter = 2;

    /// A line long enough to say whose voice it is: three words, or four CJK characters.
    public static bool Substantive(string text)
    {
        var words = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Count(w => w.Any(char.IsLetter));
        if (words >= 3) return true;
        return text.Count(c => c is >= '぀' and <= 'ヿ' or >= '一' and <= '鿿' or >= '가' and <= '힣') >= 4;
    }

    /// Voice id → 1-based speaker number, for the voices on show.
    public static Dictionary<int, int> VoiceNumbers(IReadOnlyList<TranscriptLine> lines)
    {
        var count = new Dictionary<int, int>();
        var reached = new Dictionary<int, int>();
        for (var i = 0; i < lines.Count; i++)
        {
            var l = lines[i];
            if (l.Speaker != "them" || l.Voice is not { } v || !Substantive(l.Src)) continue;
            count[v] = count.GetValueOrDefault(v) + 1;
            if (count[v] == ShownAfter) reached[v] = i;
        }
        return reached.OrderBy(kv => kv.Value).Select((kv, i) => (kv.Key, i + 1)).ToDictionary(x => x.Key, x => x.Item2);
    }

    /// Line id → 1-based speaker number; lines without one show as 对方.
    public static Dictionary<string, int> Numbers(IReadOnlyList<TranscriptLine> lines)
    {
        return Numbers(lines, VoiceNumbers(lines));
    }

    private static Dictionary<string, int> Numbers(IReadOnlyList<TranscriptLine> lines, Dictionary<int, int> number)
    {
        var outp = new Dictionary<string, int>();
        foreach (var l in lines)
            if (l.Speaker == "them" && l.Voice is { } v && number.TryGetValue(v, out var n)) outp[l.Id] = n;
        return outp;
    }

    /// Speaker number → name: the user's, else the AI's guess (unless the user turned it down).
    public static Dictionary<int, string> Names(Session s) => Names(s, null);

    private static Dictionary<int, string> Names(Session s, Dictionary<int, int>? voiceNumbers)
    {
        var outp = new Dictionary<int, string>();
        if (s.VoiceNames == null && s.VoiceGuesses == null) return outp;
        foreach (var (v, n) in voiceNumbers ?? VoiceNumbers(s.Lines))
        {
            if (s.VoiceNames?.TryGetValue(v.ToString(), out var mine) == true)
            {
                if (mine.Length > 0) outp[n] = mine;
            }
            else if (s.VoiceGuesses?.TryGetValue(v.ToString(), out var g) == true)
            {
                outp[n] = g.Name;
            }
        }
        return outp;
    }

    /// "George", else "发言人 2".
    public static string Label(int number, IReadOnlyDictionary<int, string> names) =>
        names.TryGetValue(number, out var n) ? n : $"发言人 {number}";

    private static readonly System.Text.RegularExpressions.Regex NumberedSpeaker = new(@"发言人\s?(\d+)");

    /// "发言人1 说…" with the name given since: "测试 说…". Unnamed speakers stay as they are.
    public static string WithNames(string text, IReadOnlyDictionary<int, string> names) =>
        names.Count == 0 || text.Length == 0 ? text
            : NumberedSpeaker.Replace(text, m => int.TryParse(m.Groups[1].Value, out var n) && names.TryGetValue(n, out var name) && name.Length > 0 ? name : m.Value);

    /// The notes as they should read now. The AI writes them with the labels of the moment ("发言人1"),
    /// and a speaker named afterwards should be called by that name everywhere, without rewriting
    /// the notes. Returns a copy; the stored notes are left alone.
    public static MeetingNotes WithNames(MeetingNotes notes, IReadOnlyDictionary<int, string> names)
    {
        if (names.Count == 0) return notes;
        var c = System.Text.Json.JsonSerializer.Deserialize<MeetingNotes>(System.Text.Json.JsonSerializer.Serialize(notes, Json.Options), Json.Options)!;
        string R(string s) => WithNames(s, names);
        string? Rn(string? s) => s == null ? null : WithNames(s, names);
        void Items(List<NoteItem>? items)
        {
            if (items == null) return;
            foreach (var i in items)
            {
                i.Text = R(i.Text);
                i.Owner = Rn(i.Owner);
            }
        }
        c.Title = Rn(c.Title);
        c.Summary = R(c.Summary);
        foreach (var t in c.Topics)
        {
            t.Title = R(t.Title);
            t.Summary = R(t.Summary);
            t.Points = t.Points.Select(R).ToList();
            if (t.Fishbone is { } f)
            {
                f.Question = R(f.Question);
                foreach (var b in f.Branches)
                {
                    b.Label = R(b.Label);
                    b.Detail = R(b.Detail);
                }
            }
        }
        Items(c.Conclusions);
        Items(c.Todos);
        if (c.Sections != null) foreach (var s in c.Sections) Items(s.Items);
        foreach (var term in c.Terms) term.Note = R(term.Note);
        return c;
    }

    /// What a line shows as its speaker: 我, a speaker's name or number, or 发言人 while the voice has no number yet.
    public static string Who(TranscriptLine l, IReadOnlyDictionary<string, int> numbers, IReadOnlyDictionary<int, string> names) =>
        l.Speaker == "me" ? "我" : numbers.TryGetValue(l.Id, out var n) ? Label(n, names) : "发言人";

    public static int ShownCount(IReadOnlyList<TranscriptLine> lines) => Numbers(lines).Values.Distinct().Count();

    /// One merged logical speaker: multiple raw voices renamed to the same non-empty name are
    /// combined into one person sharing the earliest speaker number's color while keeping raw voice ids intact.
    public sealed record SpeakerGroup(
        string DisplayName,
        bool IsNamed,
        int ColorNumber,
        IReadOnlyList<(int Voice, int Number)> Members,
        int LineCount,
        string? Evidence)
    {
        // Line counts and AI evidence can change on every recording update; neither changes the editor's identity.
        public bool HasSameEditor(SpeakerGroup other) => DisplayName == other.DisplayName && IsNamed == other.IsNamed
            && ColorNumber == other.ColorNumber && Members.SequenceEqual(other.Members);
    }

    /// Groups displayed speakers by identical non-empty names (case-insensitive, trimmed).
    /// Unnamed speakers remain separate so nothing is merged accidentally.
    public static List<SpeakerGroup> Groups(Session s)
    {
        var voices = VoiceNumbers(s.Lines);
        return Groups(s, voices, Names(s, voices));
    }

    private static List<SpeakerGroup> Groups(Session s, Dictionary<int, int> voiceNumbers, Dictionary<int, string> names)
    {
        if (voiceNumbers.Count == 0) return [];
        var lineCounts = new Dictionary<int, int>();
        foreach (var l in s.Lines)
            if (l.Speaker == "them" && l.Voice is { } v)
                lineCounts[v] = lineCounts.GetValueOrDefault(v) + 1;

        var groups = new List<SpeakerGroup>();
        var byName = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var (voice, number) in voiceNumbers.OrderBy(kv => kv.Value))
        {
            var hasName = names.TryGetValue(number, out var rawName) && !string.IsNullOrWhiteSpace(rawName);
            var trimmed = hasName ? rawName!.Trim() : "";
            var count = lineCounts.GetValueOrDefault(voice);
            var evidence = s.VoiceNames?.ContainsKey(voice.ToString()) != true
                && s.VoiceGuesses?.GetValueOrDefault(voice.ToString()) is { } g ? g.Evidence : null;

            if (hasName && byName.TryGetValue(trimmed, out var idx))
            {
                var existing = groups[idx];
                var members = new List<(int Voice, int Number)>(existing.Members) { (voice, number) };
                groups[idx] = existing with
                {
                    Members = members,
                    LineCount = existing.LineCount + count,
                    Evidence = existing.Evidence ?? evidence,
                };
            }
            else
            {
                var label = hasName ? trimmed : $"发言人 {number}";
                if (hasName) byName[trimmed] = groups.Count;
                groups.Add(new SpeakerGroup(label, hasName, number, [(voice, number)], count, evidence));
            }
        }
        return groups;
    }

    /// Maps each raw speaker number to its unified color number (merged same-name speakers share one color).
    public static Dictionary<int, int> ColorNumbers(Session s) => ColorNumbers(Groups(s));

    private static Dictionary<int, int> ColorNumbers(List<SpeakerGroup> groups)
    {
        var map = new Dictionary<int, int>();
        foreach (var g in groups)
            foreach (var (_, num) in g.Members)
                map[num] = g.ColorNumber;
        return map;
    }

    /// Resolve the display threshold once per refresh, not separately for every label and color.
    public static (Dictionary<string, int> Numbers, Dictionary<int, string> Names, Dictionary<int, int> Colors) ForDisplay(Session s)
    {
        var voices = VoiceNumbers(s.Lines);
        var names = Names(s, voices);
        return (Numbers(s.Lines, voices), names, ColorNumbers(Groups(s, voices, names)));
    }
}

/// Asks the AI who 发言人 1, 2… are, from how people address each other. Only text is sent; a guess is a
/// suggestion the user can change.
public static class SpeakerNameGuess
{
    public const int EvidenceReach = 2;

    /// The transcript as the AI sees it, newest 400 lines, with speaker labels; nil when no voices are shown.
    public static string? Content(Session s)
    {
        var numbers = SpeakerLabels.Numbers(s.Lines);
        if (numbers.Count == 0) return null;
        var lines = s.Lines.Skip(Math.Max(0, s.Lines.Count - 400)).ToList();
        var sb = new System.Text.StringBuilder("Meeting transcript. Speakers: 你 = the user; 发言人N = one person on the other side, told apart by voice; 对方 = someone on the other side, not identified.\n");
        for (var i = 0; i < lines.Count; i++)
        {
            var l = lines[i];
            var who = l.Speaker == "me" ? "你" : numbers.TryGetValue(l.Id, out var n) ? $"发言人{n}" : "对方";
            sb.Append($"[L{i + 1} {TranscriptExport.Clock(l.T)} {who}] {l.Src}\n");
        }
        return sb.ToString();
    }

    public const string Instruction =
        "Who are the people labelled 发言人N? Name one only when the transcript makes it clear: they " +
        "introduce themselves on a line labelled with their own 发言人N; someone addresses them by name just " +
        "before or after they speak (\"Thanks, George\" right after 发言人1's answer: 发言人1 is George); " +
        "or others name them as they speak. A name on a 对方 line, or far from any line of 发言人N (an advert, " +
        "a clip, people introducing themselves on another show), is not theirs. Speech recognition writes " +
        "names by ear and often misspells them: for a public figure (an official, an executive, a presenter) " +
        "recognisable from the name and what is said, write the name as the news spells it (\"Jensen Hwang\" " +
        "→ \"Jensen Huang\"); otherwise as written. Leave out anyone " +
        "you are unsure of. Reply as JSON: {\"speakers\": [{\"speaker\": 2, \"name\": \"George\", \"evidence\": \"L12\"}]}, " +
        "the evidence being the line with the name; an empty list if none. Check each name's spelling before replying.";

    public static Dictionary<int, VoiceGuess> Parse(string reply, Session s) => Read(reply, s).Found;

    /// Voice id → guess. A name with no line of that voice near its evidence is refuted; a name given
    /// to two voices goes to the one with more lines.
    public static (Dictionary<int, VoiceGuess> Found, Dictionary<int, string> Refuted) Read(string reply, Session s)
    {
        var found = new Dictionary<int, VoiceGuess>();
        var refuted = new Dictionary<int, string>();
        JsonArray? list;
        try
        {
            var a = reply.IndexOf('{');
            var b = reply.LastIndexOf('}');
            list = a >= 0 && b > a ? JsonNode.Parse(reply[a..(b + 1)])?["speakers"] as JsonArray : null;
        }
        catch { return (found, refuted); }
        if (list == null) return (found, refuted);
        var voiceOf = SpeakerLabels.VoiceNumbers(s.Lines).ToDictionary(kv => kv.Value, kv => kv.Key);
        var lines = s.Lines.Skip(Math.Max(0, s.Lines.Count - 400)).ToList();
        int Count(int v) => s.Lines.Count(l => l.Voice == v);
        static string Text(JsonNode? n) => n is JsonValue jv ? jv.ToString() : "";
        foreach (var item in list.OfType<JsonObject>())
        {
            if (!int.TryParse(Text(item["speaker"]), out var number) || !voiceOf.TryGetValue(number, out var v)) continue;
            var name = Text(item["name"]).Trim();
            if (name.Length == 0 || name.Length > 40) continue;
            var e = Text(item["evidence"]);
            var digits = new string(e.SkipWhile(c => !char.IsDigit(c)).TakeWhile(char.IsDigit).ToArray());
            var ok = int.TryParse(digits, out var ln) && ln - 1 >= 0 && ln - 1 < lines.Count;
            var i = ln - 1;
            if (!ok || !lines.Skip(Math.Max(0, i - EvidenceReach)).Take(Math.Min(lines.Count - 1, i + EvidenceReach) - Math.Max(0, i - EvidenceReach) + 1)
                    .Any(l => l.Speaker == "them" && l.Voice == v))
            {
                refuted[v] = name;
                continue;
            }
            var other = found.FirstOrDefault(kv => kv.Value.Name == name);
            if (other.Value != null)
            {
                if (Count(other.Key) >= Count(v)) continue;
                found.Remove(other.Key);
            }
            var l0 = lines[i];
            var quote = l0.Src.Length > 60 ? l0.Src[..60] + "…" : l0.Src;
            found[v] = new VoiceGuess(name, $"{TranscriptExport.Clock(l0.T)} “{quote}”");
        }
        return (found, refuted);
    }
}

/// Optional inference, distinct from on-device voice numbering. Recheck consent after queueing.
public sealed class SpeakerNamer(AiClient ai, SessionStore store, Func<bool>? allowed = null)
{
    private readonly Dictionary<string, int> askedAt = new();
    private readonly HashSet<string> busy = [];

    public void Guess(string id, bool force = false)
    {
        if (allowed?.Invoke() != true || !ai.HasKey || store.Get(id) is not { } s) return;
        lock (busy)
        {
            if (busy.Contains(id)) return;
            if (!force && s.Lines.Count < askedAt.GetValueOrDefault(id, -1000) + 20) return;
            var numbers = SpeakerLabels.VoiceNumbers(s.Lines);
            // Everyone already has a name the user gave: nothing to ask.
            if (numbers.Count == 0 || numbers.Keys.All(v => s.VoiceNames?.ContainsKey(v.ToString()) == true)) return;
            busy.Add(id);
            askedAt[id] = s.Lines.Count;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                var snapshot = new Session { Id = s.Id, Lines = store.LinesOf(id), VoiceNames = s.VoiceNames, VoiceGuesses = s.VoiceGuesses };
                if (SpeakerNameGuess.Content(snapshot) is not { } content) return;
                var reply = await ai.Chat(content, SpeakerNameGuess.Instruction, AiClient.Priority.Notes, json: true,
                    maxTokens: 400, canSend: allowed);
                if (!allowed()) return;
                var (found, refuted) = SpeakerNameGuess.Read(reply, snapshot);
                if (found.Count == 0 && refuted.Count == 0) return;
                store.Mutate(id, x =>
                {
                    x.VoiceGuesses ??= new();
                    foreach (var (v, name) in refuted)
                        if (x.VoiceGuesses.TryGetValue(v.ToString(), out var g) && g.Name == name) x.VoiceGuesses.Remove(v.ToString());
                    foreach (var (v, g) in found) x.VoiceGuesses[v.ToString()] = g;
                });
                Log.Debug($"speakers: {found.Count} names guessed");
            }
            catch (Exception e)
            {
                Log.Debug($"speakers: name guess failed {(e as AiException)?.Failure.ToString() ?? e.GetType().Name}");
            }
            finally
            {
                lock (busy) busy.Remove(id);
            }
        });
    }
}
