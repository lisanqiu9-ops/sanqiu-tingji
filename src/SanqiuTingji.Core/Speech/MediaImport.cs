using SanqiuTingji.Audio;
using SanqiuTingji.Localization;
using NAudio.Wave;
using SherpaOnnx;
using System.Collections.Concurrent;

namespace SanqiuTingji.Speech;

public sealed record MediaImportProgress(double Fraction, double ProcessedSeconds, double TotalSeconds, int LinesCount);

public static class MediaImport
{
    private const float MaxSpeechSeconds = 12f;
    private const int HistorySeconds = 30;
    // SenseVoice self-attention is quadratic in padded batch length: decoding clips individually
    // avoids zero-padding short utterances up to the longest clip in a batch.
    private const int BatchSize = 1;

    public static Task<Session> Recognize(string path, Recognizer recognizer, ModelStore models,
        bool distinguishVoices, IProgress<double>? progress, CancellationToken token) =>
        Recognize(path, recognizer, models, distinguishVoices,
            progress == null ? null : new Progress<MediaImportProgress>(p => progress.Report(p.Fraction)), token);

    public static Task<Session> Recognize(string path, Recognizer recognizer, ModelStore models,
        bool distinguishVoices, IProgress<MediaImportProgress>? progress, CancellationToken token) =>
        Recognize(path, recognizer, models, distinguishVoices, progress, token, sharedVoiceprints: null);

    public static async Task<Session> Recognize(string path, Recognizer recognizer, ModelStore models,
        bool distinguishVoices, IProgress<MediaImportProgress>? progress, CancellationToken token,
        Voiceprints? sharedVoiceprints)
    {
        token.ThrowIfCancellationRequested();
        double duration;
        using (var reader = new MediaFoundationReader(path)) duration = reader.TotalTime.TotalSeconds;
        if (duration <= 0) throw new InvalidOperationException(L.T("文件没有可识别的音轨"));

        return await Task.Run(() => RecognizeOfflineBatched(path, duration, recognizer, models, distinguishVoices, sharedVoiceprints, progress, token), token)
            .ConfigureAwait(false);
    }

    private sealed record PendingSpeech(float[] Samples, long StartSample, bool Cut);

    /// Offline file import pipeline:
    /// Audio file -> Silero VAD segmentation -> padding-free SenseVoice decode
    /// -> anchor-probed TurnFinder with reusable CAM++ voiceprints -> SpeakerTagger (0 redundant embeds).
    private static Session RecognizeOfflineBatched(
        string path,
        double duration,
        Recognizer recognizer,
        ModelStore models,
        bool distinguishVoices,
        Voiceprints? sharedVoiceprints,
        IProgress<MediaImportProgress>? progress,
        CancellationToken token)
    {
        using var ownedPrints = distinguishVoices && sharedVoiceprints == null ? new Voiceprints(models) : null;
        var prints = distinguishVoices ? (sharedVoiceprints ?? ownedPrints) : null;
        var tagger = new SpeakerTagger(() => prints);
        var result = new Session
        {
            Title = Path.GetFileNameWithoutExtension(path),
            Renamed = true,
            // The recording's own time, so lines and notes show when things were said.
            StartedAt = MediaTime.RecordedStartUtc(path, duration) ?? DateTime.UtcNow,
            HasAudio = false,
        };
        result.EndedAt = result.StartedAt.AddSeconds(duration);

        tagger.Merged += (from, into) =>
        {
            foreach (var line in result.Lines.Where(l => l.Voice == from)) line.Voice = into;
        };

        var rate = Recognizer.SampleRate;
        var vadConfig = new VadModelConfig();
        vadConfig.SileroVad.Model = models.Vad;
        vadConfig.SileroVad.Threshold = 0.5f;
        vadConfig.SileroVad.MinSilenceDuration = 0.3f;
        vadConfig.SileroVad.MinSpeechDuration = 0.16f;
        vadConfig.SileroVad.MaxSpeechDuration = MaxSpeechSeconds;
        vadConfig.SileroVad.WindowSize = 512;
        vadConfig.SampleRate = rate;
        vadConfig.NumThreads = 1;
        vadConfig.Provider = "cpu";

        using var vad = new VoiceActivityDetector(vadConfig, 60);
        using var source = new FileSource(path, realTime: false);
        using var queue = new BlockingCollection<float[]>(64);

        string? failure = null;
        source.Samples += chunk =>
        {
            if (token.IsCancellationRequested) return;
            try { queue.Add(chunk, token); }
            catch (OperationCanceledException) { }
            catch (InvalidOperationException) { }
        };
        source.Failed += message =>
        {
            failure = message;
            queue.CompleteAdding();
        };
        source.Finished += () => queue.CompleteAdding();

        long lastReportTicks = 0;
        double processedSeconds = 0;
        void Report(bool force = false)
        {
            if (progress == null) return;
            var now = Environment.TickCount64;
            if (!force && now - Volatile.Read(ref lastReportTicks) < 250) return;
            Volatile.Write(ref lastReportTicks, now);
            var clamped = Math.Min(duration, processedSeconds);
            var frac = force ? 1.0 : Math.Min(0.99, clamped / duration);
            progress.Report(new MediaImportProgress(frac, clamped, duration, result.Lines.Count));
        }

        var batch = new List<PendingSpeech>(BatchSize);
        var turnFinder = prints != null ? new TurnFinder(prints.Embed, tagger.Nearest) : null;

        void FlushBatch()
        {
            if (batch.Count == 0) return;
            token.ThrowIfCancellationRequested();

            var clips = batch.Select(b => b.Samples).ToList();
            var decoded = recognizer.RecognizeBatch(clips, BatchSize);

            for (var i = 0; i < batch.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var item = batch[i];
                var whole = decoded[i];
                var startSec = item.StartSample / (double)rate;
                var endSec = (item.StartSample + item.Samples.Length) / (double)rate;
                processedSeconds = Math.Max(processedSeconds, endSec);

                if (string.IsNullOrWhiteSpace(whole.Text)) continue;

                IReadOnlyList<int> cuts = [];
                IReadOnlyList<float[]?> piecePrints = [];
                if (turnFinder != null && item.Samples.Length >= 2 * TurnFinder.MinSentence * rate)
                {
                    try
                    {
                        var found = turnFinder.Find(item.Samples, whole.SentenceEnds());
                        cuts = found.Cuts;
                        piecePrints = found.PiecePrints;
                    }
                    catch (Exception e) { Log.Debug($"import: turn split failed {e.Message}"); }
                }

                var edges = new List<int>(cuts.Count + 2) { 0 };
                edges.AddRange(cuts);
                edges.Add(item.Samples.Length);

                List<Recognized>? splitRecognized = null;
                if (cuts.Count > 0)
                {
                    var splitSeconds = cuts.Select(p => p / (double)rate).ToList();
                    splitRecognized = whole.TrySplitAtSentenceBoundaries(splitSeconds, recognizer.Fix);
                }

                for (var k = 0; k + 1 < edges.Count; k++)
                {
                    var piece = cuts.Count == 0 ? item.Samples : item.Samples[edges[k]..edges[k + 1]];
                    var r = cuts.Count == 0
                        ? whole
                        : splitRecognized != null
                            ? splitRecognized[k]
                            : recognizer.Recognize(piece);

                    var text = HeardText.Clean(r.Text);
                    if (!text.Any(char.IsLetterOrDigit)) continue;

                    var pieceStart = (item.StartSample + edges[k]) / (double)rate;
                    var pieceEnd = (item.StartSample + edges[k + 1]) / (double)rate;
                    if (pieceStart >= duration) continue;

                    var cachedPrint = k < piecePrints.Count ? piecePrints[k] : null;
                    int? voice = prints != null && SpeakerLabels.Substantive(text)
                        ? tagger.Voice(piece, cachedPrint)
                        : null;

                    result.Lines.Add(new TranscriptLine
                    {
                        Id = Guid.NewGuid().ToString("N"),
                        T = Math.Min(duration, pieceStart),
                        End = Math.Min(duration, pieceEnd),
                        Src = text,
                        SrcLang = r.Lang,
                        Fixes = LineFix.Kept(r.Fixes, text)?.ToList(),
                        Voice = voice,
                    });
                }
            }

            batch.Clear();
            Report();
        }

        var history = new float[HistorySeconds * rate];
        long fed = 0;
        long consumed = 0;
        long runStart = -1;

        static float[] SliceHistory(float[] buf, long from, long to)
        {
            from = Math.Max(from, to - buf.Length);
            var n = (int)Math.Max(0, to - from);
            var outp = new float[n];
            for (var i = 0; i < n; i++) outp[i] = buf[(from + i) % buf.Length];
            return outp;
        }

        using var reg = token.Register(() =>
        {
            source.Stop();
            try { queue.CompleteAdding(); } catch { }
        });

        void QueueSpeech(float[] samples, long start, bool cut)
        {
            var end = start + samples.Length;
            samples = SpeechOnset.Restore(history, fed, consumed, ref start, samples);
            consumed = end;
            batch.Add(new PendingSpeech(samples, start, cut));
            if (batch.Count >= BatchSize) FlushBatch();
        }

        source.Start();
        try
        {
            foreach (var chunk in queue.GetConsumingEnumerable(token))
            {
                for (var i = 0; i < chunk.Length; i++) history[(fed + i) % history.Length] = chunk[i];
                fed += chunk.Length;
                vad.AcceptWaveform(chunk);

                while (!vad.IsEmpty())
                {
                    var seg = vad.Front();
                    var samples = seg.Samples;
                    long start = seg.Start;
                    vad.Pop();
                    if (start + samples.Length - consumed < rate / 10) continue;
                    if (start < consumed)
                    {
                        samples = samples[(int)(consumed - start)..];
                        start = consumed;
                    }
                    var cut = samples.Length >= (MaxSpeechSeconds - 0.5f) * rate;
                    QueueSpeech(samples, start, cut);
                    runStart = vad.IsSpeechDetected() ? consumed : -1;
                }

                if (vad.IsSpeechDetected())
                {
                    if (runStart < 0) runStart = Math.Max(consumed, fed - rate / 2);
                    if (fed - runStart >= (MaxSpeechSeconds + 1) * rate)
                    {
                        var samples = SliceHistory(history, runStart, fed);
                        QueueSpeech(samples, runStart, true);
                        runStart = fed;
                    }
                }
                else
                {
                    runStart = -1;
                }

                // Keep progress responsive even during long silent stretches.
                if (batch.Count == 0 && fed / (double)rate > processedSeconds + 5)
                {
                    processedSeconds = fed / (double)rate;
                    Report();
                }
            }

            // Flush any trailing VAD speech segment at EOF.
            var fallbackStart = vad.IsSpeechDetected() && runStart >= 0 ? Math.Max(consumed, runStart) : -1;
            var gotTail = false;
            vad.Flush();
            while (!vad.IsEmpty())
            {
                var seg = vad.Front();
                var samples = seg.Samples;
                long start = seg.Start;
                vad.Pop();
                var skip = (int)Math.Clamp(consumed - start, 0, samples.Length);
                var end = (int)Math.Clamp(fed - start, 0, samples.Length);
                if (end <= skip) continue;
                QueueSpeech(samples[skip..end], start + skip, false);
                gotTail = true;
            }
            if (!gotTail && fallbackStart >= 0 && fed - fallbackStart >= rate / 10)
                QueueSpeech(SliceHistory(history, fallbackStart, fed), fallbackStart, false);

            FlushBatch();
        }
        finally
        {
            source.Stop();
        }

        token.ThrowIfCancellationRequested();
        if (failure != null) throw new InvalidOperationException(failure);
        if (result.Lines.Count == 0) throw new InvalidOperationException(L.T("文件中未识别到语音"));
        Report(force: true);
        return result;
    }
}
