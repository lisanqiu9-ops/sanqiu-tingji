using SanqiuTingji.Localization;
using System.Diagnostics;
using SanqiuTingji.Audio;
using SherpaOnnx;

namespace SanqiuTingji.Speech;

/// A finished stretch of speech. `Start`/`End`: seconds of audio since listening began. `Cut`: the
/// line was ended because it ran long, not at a pause, so the next one may carry it on.
/// `Samples`: the stretch's audio (16 kHz mono), for telling whose voice it is. `NewSpeaker`: it was
/// cut off the stretch before it because the voice changed there, so it never joins that line.
/// `Channel`: where it was heard (0: what the PC plays, 1: the microphone).
/// `Fixes`: what the user's glossary corrected in it (shown underlined in the transcript).
public sealed record HeardSegment(string Text, string Lang, double Start, double End, bool Cut, float[]? Samples = null,
    bool NewSpeaker = false, int Channel = 0, IReadOnlyList<LineFix>? Fixes = null, float[]? Voiceprint = null);

/// Audio → Silero VAD → SenseVoice. A sentence ends at a pause (or after 12 s of unbroken speech);
/// while someone is talking, the speech so far is decoded again every ~0.6 s for the live (partial)
/// line. With `BothEnds`, what the PC plays and the microphone are heard as two channels, each
/// with its own VAD on its own thread, sharing the recognizer: two people talking at once (the far
/// side in the video, me in the room) are two lines, never one garbled one. Events fire on the
/// channels' threads.
public sealed class ListenEngine : IDisposable
{
    public event Action<string, string>? Partial;   // text, lang ("" clears)
    public event Action<HeardSegment>? Final;
    public event Action<string>? Failed;
    // Imports share the engine, but do not inherit the meeting's source-language policy.
    internal bool MeetingOriginalsOnly { get; set; }
    internal event Action<int>? RejectedOriginal;
    /// Every chunk heard, 16 kHz mono, per channel, on that channel's thread (for keeping the recording).
    public event Action<int, float[]>? Audio;

    public bool IsRunning { get; private set; }
    /// Where another person starts talking inside a stretch of speech (sample offsets; empty: one
    /// voice, or speakers aren't told apart). Each part becomes its own line: in a quick exchange
    /// with no pause the VAD hands over both people at once.
    /// Gets the stretch and its recognition (with sentence ends).
    public Func<float[], Recognized, IReadOnlyList<int>>? Turns { get; set; }
    /// Preferred turn finder hook that also returns reusable per-piece voiceprints (avoids running CAM++ twice).
    public Func<float[], Recognized, TurnFinder.TurnResult>? TurnsWithPrints { get; set; }
    /// Seconds of audio processed since Start (the first channel's clock).
    public double FedSeconds => channels.Count == 0 ? 0 : Interlocked.Read(ref channels[0].Fed) / (double)Recognizer.SampleRate;

    /// Seconds accepted for playback: the longer channel determines mixed track length.
    public double ElapsedSeconds => channels.Count == 0 ? 0 : channels.Max(c => c.Queue.Samples) / (double)Recognizer.SampleRate;
    public void SetPaused(bool paused)
    {
        if (paused)
        {
            foreach (var c in channels) c.Queue.SetPaused(true);
            foreach (var c in channels) c.Source.BeforePause();
            return;
        }
        var commonSample = channels.Count == 0 ? 0 : channels.Max(c => c.Queue.Samples);
        foreach (var c in channels) c.Source.AfterPause();
        foreach (var c in channels) c.Queue.SetPaused(false, commonSample);
    }

    private const float MaxSpeech = 12f;
    private static readonly TimeSpan PartialEvery = TimeSpan.FromMilliseconds(600);
    private static readonly TimeSpan MaxAdaptivePartialInterval = TimeSpan.FromSeconds(4);
    private const int PartialBacklogLimitSamples = Recognizer.SampleRate; // skip preview if >1 s audio is queued
    private const int LeadingSilencePadMs = 120;
    private const int LeadingProbeMs = 80;
    private const float LeadingAbruptPeakThreshold = 0.005f;
    private const int HistorySeconds = 30;
    /// The live line decodes only the last few seconds: a long stretch (a reverberant room has no
    /// pauses) would cost more on every refresh, and the finished line is decoded whole anyway.
    private const int PartialSeconds = 6;

    /// Computes the next partial-preview interval with CPU backpressure: ensures preview decode
    /// time stays at or below ~25% of wall time (4x last decode cost, capped at 4 s).
    internal static TimeSpan NextPartialInterval(
        TimeSpan baseInterval,
        TimeSpan lastDecodeCost,
        bool bothTalking,
        bool isMicEcho)
    {
        var every = bothTalking ? TimeSpan.FromTicks(baseInterval.Ticks * 2) : baseInterval;
        if (isMicEcho) every = TimeSpan.FromTicks(baseInterval.Ticks * 5);
        var adaptiveTicks = Math.Min(lastDecodeCost.Ticks * 4, MaxAdaptivePartialInterval.Ticks);
        var adaptive = TimeSpan.FromTicks(Math.Max(0, adaptiveTicks));
        return adaptive > every ? adaptive : every;
    }

    /// Prepends short leading silence when a VAD cut starts abruptly with speech energy right at
    /// sample 0, preventing offline CTC/SenseVoice decoders from swallowing the opening syllable.
    internal static (float[] Audio, float PadSeconds) PadLeadingSilenceIfNeeded(
        float[] samples,
        int sampleRate = Recognizer.SampleRate)
    {
        if (samples.Length == 0 || sampleRate <= 0) return (samples, 0f);
        var probe = Math.Min(samples.Length, sampleRate * LeadingProbeMs / 1000);
        var abrupt = false;
        for (var i = 0; i < probe; i++)
        {
            if (MathF.Abs(samples[i]) > LeadingAbruptPeakThreshold)
            {
                abrupt = true;
                break;
            }
        }
        if (!abrupt) return (samples, 0f);
        var padSamples = sampleRate * LeadingSilencePadMs / 1000;
        var padded = new float[padSamples + samples.Length];
        Array.Copy(samples, 0, padded, padSamples, samples.Length);
        return (padded, padSamples / (float)sampleRate);
    }

    /// Compensates token timestamps after prepending leading silence so sentence boundaries remain
    /// aligned with the original unpadded clip offsets.
    internal static Recognized ShiftTimestamps(Recognized r, float offsetSeconds)
    {
        if (offsetSeconds <= 0f || r.Times == null || r.Times.Length == 0) return r;
        var shifted = new float[r.Times.Length];
        for (var i = 0; i < r.Times.Length; i++)
            shifted[i] = MathF.Max(0f, r.Times[i] - offsetSeconds);
        return r with { Times = shifted };
    }

    private readonly Recognizer recognizer;
    private readonly ModelStore models;
    private List<Channel> channels = [];
    private TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CancellationTokenSource cancellation = new();
    private readonly object partialGate = new();
    /// Completes after queued audio and the trailing sentence have been decoded.
    public Task Completion => completion.Task;
    /// File EOF closes input without dropping queued speech.
    public void CompleteInput() { foreach (var c in channels) c.Queue.CompleteAdding(); }
    public void CancelInput() { cancellation.Cancel(); CompleteInput(); }

    private sealed class Channel(int index, IAudioSource source)
    {
        public readonly int Index = index;
        public readonly IAudioSource Source = DeviceBoundary.Wrap(source);
        public readonly RecordingInput Queue = new();
        public bool NewStretch;
        public int Rejected, Echoes, TooShort, Restored, Recovered, MovedCuts;
        /// The last 30 s heard, as a ring; the microphone channel reads the PC's to tell its echo.
        public readonly float[] History = new float[HistorySeconds * Recognizer.SampleRate];
        public long Fed;
        public Thread? Worker;
        public Action<float[]>? Feed;
        public string Partial = "", PartialLang = "";
    }

    public ListenEngine(Recognizer recognizer, ModelStore models)
    {
        this.recognizer = recognizer;
        this.models = models;
    }

    public void Start(IAudioSource audio)
    {
        if (IsRunning) Stop();
        IsRunning = true;
        completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        cancellation = new();
        var token = cancellation.Token;
        var both = audio as BothEnds;
        var list = new List<Channel> { new(0, both?.Pc ?? audio) };
        if (both?.Mic != null) list.Add(new Channel(1, both.Mic));
        // A meeting ended mid-sentence left its channel holding the live line: a new meeting's
        // channels are new, and that one would never let go (no subtitles in the second meeting).
        lock (partialGate)
        {
            showing = null;
            pcSaid = "";
        }
        channels = list;
        var running = list.Count;
        var done = completion;
        foreach (var c in list)
        {
            c.Worker = new Thread(() =>
            {
                try { Run(c, token, c.Source.CanWait); }
                finally
                {
                    c.Queue.CompleteAdding();
                    if (Interlocked.Decrement(ref running) == 0) done.TrySetResult();
                }
            }) { IsBackground = true, Name = "listen-" + c.Index, Priority = ThreadPriority.AboveNormal };
            c.Worker.Start();
            var mute = c.Index == 1 ? both?.MuteMic : null;
            c.Feed = samples =>
            {
                // While I hold the interpreting key my words become a 我 line of their own.
                if (mute?.Invoke() == true) samples = new float[samples.Length];
                c.Queue.Feed(samples, c.Source.CanWait);
            };
            c.Source.Samples += c.Feed;
            c.Source.Failed += OnFailed;
        }
        foreach (var c in list)
        {
            if (c.Index == 1)
            {
                // A missing or broken microphone must not stop the meeting: the PC's side carries on.
                c.Source.Failed -= OnFailed;
                c.Source.Failed += m => Log.Debug($"listen: microphone left out ({m})");
            }
            c.Source.Start();
        }
    }

    private void OnFailed(string message) => Failed?.Invoke(message);

    public void Stop()
    {
        if (!IsRunning) return;
        IsRunning = false;
        // Close both inputs at the stop boundary, before a slow device teardown on either channel.
        CompleteInput();
        foreach (var c in channels)
        {
            if (c.Feed != null) c.Source.Samples -= c.Feed;
            c.Source.Failed -= OnFailed;
            try { c.Source.Dispose(); }
            catch (Exception e) { Log.Debug($"listen: channel {c.Index} close failed {e.GetType().Name}"); }
        }
        // Each channel finishes its last sentence; the recognizer must outlive them.
        foreach (var c in channels) c.Worker?.Join();
    }

    /// Text kept and text heard after it: a space between them unless they are written without one.
    private static string Glue(string kept, string next) =>
        kept.Length > 0 && kept[^1] < 128 && next.Length > 0 && !char.IsWhiteSpace(next[0]) ? kept + " " + next : kept + next;

    // Meeting originals keep punctuation as heard (including leading minus signs and decimals).
    private string DisplayText(string text) => MeetingOriginalsOnly ? text.Trim() : HeardText.Clean(text);

    private static bool ClauseEnd(char ch) => ch is '。' or '？' or '！' or '，' or '、' or '；' or '?' or '!' or '.' or ',' or ';';
    private static bool SentenceEnd(char ch) => ch is '。' or '？' or '！' or '?' or '!' or '.';

    /// A line being said this long is ended at its last sentence end (else clause end), as Cicada does:
    /// the live line stays a sentence or so, and only that much can still change on screen.
    internal static bool LongLine(string text) =>
        HeardText.IsCjk(text) ? text.Count(char.IsLetterOrDigit) >= 24 : text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length >= 10;

    /// Where the live line may be cut for good: just after the last clause end heard before `before`
    /// seconds into the clip (the start of the word after it), and how much of the text that is.
    /// Null when there is none.
    internal static (int Chars, double Seconds)? KeepUpTo(Recognized r, double before, bool sentences = false)
    {
        if (r.Tokens == null || r.Times == null || r.Tokens.Length != r.Times.Length) return null;
        Func<char, bool> ClauseEnd = sentences ? SentenceEnd : ListenEngine.ClauseEnd;
        (int Chars, double Seconds)? best = null;
        var marks = 0;
        for (var i = 0; i + 1 < r.Tokens.Length; i++)
        {
            var t = r.Tokens[i].Trim();
            if (t.Length == 0 || !t.Any(ClauseEnd)) continue;
            marks += t.Count(ClauseEnd);
            var j = i + 1;
            while (j < r.Tokens.Length && r.Tokens[j].Trim().All(ch => char.IsPunctuation(ch) || char.IsWhiteSpace(ch)))
            {
                marks += r.Tokens[j].Count(ClauseEnd);
                j++;
            }
            if (j >= r.Tokens.Length || r.Times[j] > before) break;
            // The same number of clause ends into the text (its glossary fixes keep the punctuation).
            var seen = 0;
            for (var k = 0; k < r.Text.Length; k++)
                if (ClauseEnd(r.Text[k]) && ++seen == marks)
                {
                    best = (k + 1, r.Times[j]);
                    break;
                }
            i = j - 1;
        }
        return best;
    }

    /// The channel whose words the live line shows, and what the PC said last (its echo comes in on the
    /// microphone a moment later, heard a little differently).
    private Channel? showing;
    private string pcSaid = "";

    /// The live line: the channel that started talking keeps it until it goes quiet; then the other's
    /// shows, unless it is only the PC's words coming back through the microphone. Each partial taking
    /// the line as it came, the two versions of one sentence (speakers and their echo) took turns on
    /// screen, a different sentence every moment.
    private void SetPartial(Channel c, string text, string lang)
    {
        lock (partialGate)
        {
            c.Partial = text;
            c.PartialLang = lang;
            // What the PC said lately, not only its line now: the microphone hears the speakers a moment
            // late, still on words the PC's line has already handed to the transcript.
            if (c.Index == 0 && text.Length > 0)
            {
                pcSaid = pcSaid.EndsWith(text, StringComparison.Ordinal) ? pcSaid : pcSaid + " " + text;
                // A sentence or two: longer, my own words would share enough letters with it to pass for echo.
                if (pcSaid.Length > 150) pcSaid = pcSaid[^150..];
            }
            // The PC's words back through the microphone are not someone talking: they never hold the line.
            bool Talking(Channel o) => o.Partial.Length > 0 && !(o.Index == 1 && EchoCheck.IsEcho(o.Partial, pcSaid));
            if (showing != null && !channels.Contains(showing)) showing = null;
            var was = showing;
            if (showing == null || !Talking(showing)) showing = Talking(c) ? c : channels.FirstOrDefault(Talking);
            if (showing == null) Partial?.Invoke("", "");
            else if (showing == c || showing != was) Partial?.Invoke(showing.Partial, showing.PartialLang);
        }
    }

    private void Run(Channel c, CancellationToken token, bool offline)
    {
        var config = new VadModelConfig();
        config.SileroVad.Model = models.Vad;
        // Microphone channel (1) often captures softer far-field room speakers: use a slightly more
        // sensitive VAD threshold than digital PC loopback (0) so quiet utterances are not missed.
        config.SileroVad.Threshold = c.Index == 1 ? 0.38f : 0.45f;
        // A reply often follows after only ~0.2–0.3 s: 0.3 s of quiet ends a line, so it starts its own.
        config.SileroVad.MinSilenceDuration = 0.3f;
        config.SileroVad.MinSpeechDuration = c.Index == 1 ? 0.12f : 0.16f;
        config.SileroVad.MaxSpeechDuration = MaxSpeech;
        config.SileroVad.WindowSize = 512;
        config.SampleRate = Recognizer.SampleRate;
        config.NumThreads = 1;
        config.Provider = "cpu";
        VoiceActivityDetector vad;
        try { vad = new VoiceActivityDetector(config, 60); }
        catch (Exception e)
        {
            Log.Debug($"listen: VAD failed {e.Message}");
            Failed?.Invoke(L.T("语音检测模型加载失败"));
            return;
        }

        var rate = Recognizer.SampleRate;
        var history = c.History;
        long fed = 0, epochStart = 0;
        long speechStart = -1;
        // Silero's own 12 s limit does not hold when there is never a pause (a reverberant room, a
        // video over music): a stretch running past it is handed on here, and what the VAD later
        // hands over up to `consumed` is left out.
        long consumed = 0, runStart = -1;
        var lastPartial = Stopwatch.StartNew();
        var lastPartialCost = TimeSpan.Zero;
        var partialShown = false;
        string lastPartialText = "";
        // The live line of a long stretch of talk: only its last PartialSeconds are decoded again each
        // time. Sliding that window anywhere cut a word in two and the line read differently every
        // time (another sentence on screen each second); it moves only to a clause end of what was
        // heard last, and the words before it stay as they were.
        long keptTo = -1;
        var kept = "";
        Recognized? lastHeard = null;
        long lastFrom = 0;
        long rejectedStretch = -1;
        long checkedTo = 0, nextCheck = 3 * rate;

        bool YieldToLiveSpeech() => token.IsCancellationRequested || (!offline &&
            (c.Queue.PendingSamples >= PartialBacklogLimitSamples ||
             channels[0].Queue.PendingSamples >= PartialBacklogLimitSamples));

        void CheckGap(long until, bool flush)
        {
            if (c.Index != 1 || !MeetingOriginalsOnly || recognizer.Language != "zh") return;
            checkedTo = Math.Max(checkedTo, Math.Max(consumed, fed - history.Length));
            if (until - checkedTo < rate) return;
            while (checkedTo < until && !YieldToLiveSpeech())
            {
                // Do not revisit audio after the corresponding PC echo history has expired.
                var gap = QuietSpeech.Find(history, ref checkedTo, until, flush);
                if (gap is not { } part) break;
                if (Interlocked.Read(ref channels[0].Fed) - part.Start > history.Length) continue;
                var candidate = Slice(history, part.Start, part.End);
                Recognized first;
                try
                {
                    first = recognizer.Recognize(candidate);
                    if (!QuietSpeech.Plausible(first, candidate.Length)) continue;
                    if (YieldToLiveSpeech()) break;
                    var check = recognizer.Recognize(candidate[(rate / 10)..^(rate / 10)]);
                    if (!QuietSpeech.Agrees(first, check))
                    {
                        // A different onset can move a syllable onto the trim boundary.
                        // Retry only longer gaps when the live channels have spare capacity.
                        if (candidate.Length < 3 * rate || YieldToLiveSpeech()) continue;
                        const int trim = Recognizer.SampleRate * 140 / 1000;
                        var retry = recognizer.Recognize(candidate[trim..^trim]);
                        if (!QuietSpeech.Agrees(first, retry)) continue;
                    }
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    // A failed optional decode must not cost the next ordinary VAD segment.
                    Log.Debug($"listen: quiet speech check skipped ({e.GetType().Name})");
                    break;
                }
                if (YieldToLiveSpeech() || Interlocked.Read(ref channels[0].Fed) - part.Start > history.Length)
                    break;
                consumed = part.End;
                if (Finish(c, candidate, part.Start, false, first)) c.Recovered++;
            }
        }

        bool Commit(float[] samples, long start, bool cut)
        {
            var end = start + samples.Length;
            var restored = SpeechOnset.Restore(history, fed, consumed, ref start, samples);
            if (restored.Length > samples.Length) c.Restored++;
            CheckGap(start, flush: true);
            // Never re-admit audio already evaluated, even when filtered as echo or non-speech.
            consumed = end;
            return Finish(c, restored, start, cut);
        }

        void FlushTail()
        {
            var fallbackStart = vad.IsSpeechDetected() && runStart >= 0 ? Math.Max(consumed, runStart) : -1;
            var gotTail = false;
            vad.Flush();
            while (!vad.IsEmpty())
            {
                var seg = vad.Front();
                var samples = seg.Samples;
                long start = epochStart + seg.Start;
                vad.Pop();
                // A forced cut may already have committed the first part of this VAD segment.
                var skip = (int)Math.Clamp(consumed - start, 0, samples.Length);
                var end = (int)Math.Clamp(fed - start, 0, samples.Length);
                if (end <= skip) continue;
                Commit(samples[skip..end], start + skip, false);
                gotTail = true;
            }
            // A short detected utterance right at the boundary may never be emitted by Flush.
            // Decode only uncommitted captured audio, with the same language and echo checks.
            if (!gotTail && fallbackStart >= 0 && fed - fallbackStart >= rate / 10)
                Commit(Slice(history, fallbackStart, fed), fallbackStart, false);
            CheckGap(fed, flush: true);
        }

        try
        {
            foreach (var chunk in c.Queue.Read(token))
            {
                if (chunk == null)
                {
                    FlushTail();
                    // A fresh VAD restarts its sample clock; subsequent offsets stay on the mixed track.
                    var next = new VoiceActivityDetector(config, 60);
                    vad.Dispose();
                    vad = next;
                    epochStart = consumed = checkedTo = fed;
                    nextCheck = fed + 3 * rate;
                    runStart = speechStart = keptTo = rejectedStretch = -1;
                    kept = lastPartialText = "";
                    lastHeard = null;
                    partialShown = false;
                    c.NewStretch = true;
                    SetPartial(c, "", "");
                    continue;
                }
                Audio?.Invoke(c.Index, chunk);
                for (var i = 0; i < chunk.Length; i++) history[(fed + i) % history.Length] = chunk[i];
                fed += chunk.Length;
                Interlocked.Exchange(ref c.Fed, fed);
                vad.AcceptWaveform(chunk);

                while (!vad.IsEmpty())
                {
                    var seg = vad.Front();
                    var samples = seg.Samples;
                    long start = epochStart + seg.Start;
                    vad.Pop();
                    if (start + samples.Length <= consumed) continue;
                    if (start + samples.Length - consumed < rate / 10)
                    {
                        c.TooShort++;
                        continue;
                    }
                    if (start < consumed)
                    {
                        samples = samples[(int)(consumed - start)..];
                        start = consumed;
                    }
                    var cut = samples.Length >= (MaxSpeech - 0.5f) * rate;
                    var said = Commit(samples, start, cut);
                    // The live line continues from where this piece ended.
                    speechStart = vad.IsSpeechDetected() ? start + samples.Length : -1;
                    runStart = speechStart;
                    lastPartialText = "";
                    lastPartialCost = TimeSpan.Zero;
                    keptTo = -1;
                    kept = "";
                    lastHeard = null;
                    if (!said && partialShown) SetPartial(c, "", "");
                    partialShown = false;
                }

                if (vad.IsSpeechDetected())
                {
                    if (runStart < 0) runStart = Math.Max(consumed, fed - (long)(0.6 * rate));
                    if (fed - runStart >= (MaxSpeech + 1) * rate)
                    {
                        // Keep any audio after the pause in the ring for the next decode.
                        // The VAD remains on its original clock; consumed fences out the prefix.
                        var end = MeetingOriginalsOnly && recognizer.Language == "zh"
                            ? SpeechBoundary.AtPause(history, fed) : fed;
                        if (end != fed) c.MovedCuts++;
                        Commit(Slice(history, runStart, end), runStart, true);
                        runStart = speechStart = end;
                        lastPartialText = "";
                        lastPartialCost = TimeSpan.Zero;
                        keptTo = -1;
                        kept = "";
                        lastHeard = null;
                    }
                }
                else
                {
                    runStart = -1;
                    if (c.Index == 1 && fed >= nextCheck)
                    {
                        nextCheck = fed + 3 * rate;
                        // Keep the onset lookback available for speech that has not triggered VAD yet.
                        CheckGap(fed - 2 * rate, flush: false);
                    }
                }

                if (!offline && vad.IsSpeechDetected())
                {
                    // Silero needs ~0.3 s of speech to say so: start the live line a little earlier.
                    if (speechStart < 0) speechStart = Math.Max(consumed, fed - (long)(0.6 * rate));
                    var bothTalking = channels.Count > 1 && channels.Any(o => o != c && o.Partial.Length > 0);
                    var isMicEcho = c.Index == 1 && c.Partial.Length > 0 && EchoCheck.IsEcho(c.Partial, pcSaid);
                    var every = NextPartialInterval(PartialEvery, lastPartialCost, bothTalking, isMicEcho);
                    var backlogged = c.Queue.PendingSamples >= PartialBacklogLimitSamples;
                    if (!backlogged && speechStart != rejectedStretch && lastPartial.Elapsed >= every && fed - speechStart >= rate / 2)
                    {
                        lastPartial.Restart();
                        var from = Math.Max(speechStart, keptTo);
                        // A clause that ended two seconds ago is done: kept as it reads now, so the words
                        // already read stop changing (decoded again, earlier words came out differently).
                        if (lastHeard != null
                            && KeepUpTo(lastHeard, (fed - 2 * rate - lastFrom) / (double)rate) is { } keep
                            && lastFrom + (long)(keep.Seconds * rate) > from)
                        {
                            kept = DisplayText(Glue(kept, lastHeard.Text[..keep.Chars]));
                            keptTo = from = lastFrom + (long)(keep.Seconds * rate);
                        }
                        // No clause end to move to: slide as before.
                        if (fed - from > (PartialSeconds + 3) * rate)
                        {
                            Log.Debug($"listen: [{c.Index}] live line slid: {(fed - from) / (double)rate:0.0} s since {(keptTo > 0 ? "a clause end" : "it began")}, tokens {(lastHeard?.Tokens?.Length ?? -1)}");
                            from = fed - PartialSeconds * rate;
                        }
                        var slice = Slice(history, from, fed);
                        var decodeWatch = Stopwatch.StartNew();
                        var r = recognizer.Recognize(slice);
                        lastPartialCost = decodeWatch.Elapsed;
                        // Do not freeze a prefix or slide past a rejected utterance and show its tail.
                        // The final decode independently checks the whole stretch of audio.
                        if (MeetingOriginalsOnly && (r.Text.Length > 0 || r.OriginalText is { Length: > 0 }) && !MeetingTranscript.Allows(r))
                        {
                            rejectedStretch = speechStart;
                            lastHeard = null;
                            kept = lastPartialText = "";
                            keptTo = -1;
                            partialShown = false;
                            SetPartial(c, "", "");
                            continue;
                        }
                        lastHeard = r;
                        lastFrom = from;
                        var text = DisplayText(Glue(kept, r.Text));
                        // Long enough: the line ends at its last sentence (else clause) end heard half a
                        // second ago or more, and goes to the transcript; the live line keeps what follows.
                        var heardFor = (fed - rate / 2 - from) / (double)rate;
                        var sentence = true;
                        var ending = LongLine(text) ? KeepUpTo(r, heardFor, sentences: true) : null;
                        if (ending == null && LongLine(text))
                        {
                            ending = KeepUpTo(r, heardFor);
                            sentence = false;
                        }
                        if (ending is { } end && from + (long)(end.Seconds * rate) - speechStart >= rate)
                        {
                            var cutAt = from + (long)(end.Seconds * rate);
                            var rest = DisplayText(r.Text[end.Chars..]);
                            Commit(Slice(history, speechStart, cutAt), speechStart, cut: !sentence);
                            runStart = speechStart = cutAt;
                            keptTo = -1;
                            kept = "";
                            lastHeard = null;
                            lastPartialText = rest;
                            partialShown = rest.Length > 0;
                            SetPartial(c, rest, rest.Length > 0 ? r.Lang : "");
                            continue;
                        }
                        if (text.Length > 0 && text != lastPartialText)
                        {
                            lastPartialText = text;
                            partialShown = true;
                            SetPartial(c, text, r.Lang);
                        }
                    }
                }
                else
                {
                    speechStart = -1;
                }
            }
            // Listening stopped: whatever was being said still counts.
            FlushTail();
        }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            Log.Debug($"listen: worker {c.Index} failed {e}");
            Failed?.Invoke(L.T("识别出错：") + e.Message);
        }
        finally
        {
            vad.Dispose();
            Log.Debug($"listen: channel {c.Index} droppedSamples={c.Queue.DroppedSamples}, " +
                      $"extended={c.Restored}, tooShort={c.TooShort}, rejected={c.Rejected}, echoes={c.Echoes}, recovered={c.Recovered}, movedCuts={c.MovedCuts}");
        }
    }

    private static float[] Slice(float[] history, long from, long to)
    {
        from = Math.Max(from, to - history.Length);
        var n = (int)Math.Max(0, to - from);
        var outp = new float[n];
        for (var i = 0; i < n; i++) outp[i] = history[(from + i) % history.Length];
        return outp;
    }

    /// The microphone hearing the speakers: the PC played the same words a moment before, so it is
    /// the far side again, not someone in the room.
    private bool IsEcho(Channel c, long start, int length, string heard)
    {
        if (c.Index == 0 || channels.Count < 2) return false;
        var pc = channels[0];
        var rate = Recognizer.SampleRate;
        var from = Math.Max(0, start - (long)(EchoCheck.MaxLag * rate));
        var to = start + length + rate / 4;
        // The PC's channel may be behind on its own thread (it decodes too): wait for it, up to 2 s.
        // A finished line on the microphone can wait; a half-heard echo would pass as new words.
        for (var i = 0; i < 40 && IsRunning && !pc.Queue.IsCompleted && Interlocked.Read(ref pc.Fed) < to; i++) Thread.Sleep(50);
        to = Math.Min(to, Interlocked.Read(ref pc.Fed));
        if (to - from > pc.History.Length || to - from < rate / 2) return false;
        var played = Slice(pc.History, from, to);
        if (!EchoCheck.Playing(played)) return false;
        var said = HeardText.Clean(recognizer.Recognize(played).Text);
        var overlap = EchoCheck.Overlap(heard, said);
        Log.Debug($"listen: microphone {length / (double)rate:F1} s, {overlap:P0} of its words also played on the PC");
        return EchoCheck.IsEcho(heard, said);
    }

    private Recognized RecognizeWithLeadingPad(float[] samples)
    {
        var (audio, padSeconds) = PadLeadingSilenceIfNeeded(samples, Recognizer.SampleRate);
        var recognized = recognizer.Recognize(audio);
        return padSeconds > 0f ? ShiftTimestamps(recognized, padSeconds) : recognized;
    }

    /// Recognizes a stretch of speech, cut where the speaker changes, and hands on each part with
    /// words in it. True when anything was said.
    private bool Finish(Channel c, float[] samples, long start, bool cut, Recognized? confirmed = null)
    {
        var rate = Recognizer.SampleRate;
        var watch = Stopwatch.StartNew();
        var whole = confirmed ?? RecognizeWithLeadingPad(samples);
        if (MeetingOriginalsOnly && !MeetingTranscript.Allows(whole))
        {
            c.Rejected++;
            RejectedOriginal?.Invoke(c.Index);
            SetPartial(c, "", "");
            return false;
        }
        IReadOnlyList<int> points = [];
        IReadOnlyList<float[]?> piecePrints = [];
        if ((TurnsWithPrints != null || Turns != null) && samples.Length >= 2 * TurnFinder.MinSentence * rate)
        {
            try
            {
                if (TurnsWithPrints != null)
                {
                    var found = TurnsWithPrints(samples, whole);
                    points = found.Cuts;
                    piecePrints = found.PiecePrints;
                }
                else
                {
                    points = Turns!(samples, whole);
                }
            }
            catch (Exception e) { Log.Debug($"listen: turn split failed {e.Message}"); }
        }
        var edges = new List<int> { 0 };
        edges.AddRange(points);
        edges.Add(samples.Length);
        var aligned = points.Count > 0 ? TurnText.Align(whole, points) : null;
        var said = false;
        for (var k = 0; k + 1 < edges.Count; k++)
        {
            var piece = points.Count == 0 ? samples : samples[edges[k]..edges[k + 1]];
            var reused = aligned == null ? whole : aligned[k];
            // Never replace doubly verified words in a quiet gap with an unchecked fragment.
            if (confirmed != null && reused == null) continue;
            var r = reused ?? RecognizeWithLeadingPad(piece);
            var text = DisplayText(r.Text);
            var last = k + 2 == edges.Count;
            Log.Debug($"listen: final [{c.Index}] {piece.Length / (double)rate:F1} s audio, {text.Length} chars, {r.Lang}" +
                      (points.Count > 0 ? $", part {k + 1}/{edges.Count - 1} (speaker changed{(reused != null ? ", reused" : "")})" : "") +
                      $", {watch.ElapsedMilliseconds} ms{(cut && last ? " (cut)" : "")}");
            if (MeetingOriginalsOnly ? !MeetingTranscript.Allows(r) : !text.Any(char.IsLetter))
            {
                c.Rejected++;
                if (MeetingOriginalsOnly) { RejectedOriginal?.Invoke(c.Index); SetPartial(c, "", ""); }
                continue;
            }
            // Each part on its own: one stretch on the microphone can be the speakers' echo and then
            // me answering over it.
            if (IsEcho(c, start + edges[k], piece.Length, text))
            {
                c.Echoes++;
                Log.Debug($"listen: {piece.Length / (double)rate:F1} s on the microphone is the speakers' echo, left out");
                continue;
            }
            said = true;
            var cachedPrint = k < piecePrints.Count ? piecePrints[k] : null;
            Final?.Invoke(new HeardSegment(text, r.Lang, (start + edges[k]) / (double)rate, (start + edges[k + 1]) / (double)rate,
                cut && last, piece, NewSpeaker: c.NewStretch || k > 0, Channel: c.Index, Fixes: LineFix.Kept(r.Fixes, text), Voiceprint: cachedPrint));
            c.NewStretch = false;
        }
        return said;
    }

    public void Dispose() => Stop();
}
