using System.Collections.Concurrent;
using NAudio.MediaFoundation;
using NAudio.Wave;

namespace SanqiuTingji.Audio;

/// Persists compact per-meeting audio (16 kHz mono AAC/M4A via Windows Media Foundation, ~14-20 MB/hour)
/// under %APPDATA%\SanqiuTingji\Sessions\<id>\audio.m4a, with waveform sampling and independent deletion
/// that preserves transcripts and notes untouched.
public static class MeetingAudioStore
{
    public const string CompressedName = "audio.m4a";
    public const string FallbackName = "audio.wav";
    internal const string MixTempName = ".mix-tmp.wav";

    private static readonly object MfGate = new();
    private static bool mfStarted;
    private static readonly ConcurrentDictionary<string, (long Length, DateTime Modified, bool Ok)> Playable = new(StringComparer.OrdinalIgnoreCase);

    private static void EnsureMediaFoundation()
    {
        lock (MfGate)
        {
            if (mfStarted) return;
            MediaFoundationApi.Startup();
            mfStarted = true;
        }
    }

    public static string? FindAudioPath(SessionStore store, string sessionId)
    {
        var dir = store.Folder(sessionId);
        var m4a = Path.Combine(dir, CompressedName);
        if (Probe(m4a) == Playback.Match) return m4a;
        var wav = Path.Combine(dir, FallbackName);
        return Probe(wav) == Playback.Match ? wav : null;
    }

    // A list refresh needs only a cached playback probe. Before discarding any raw audio we always
    // decode to EOF, including files found after a crash: a valid first frame isn't enough.
    private enum Playback { Unknown, Shorter, Match, Longer }

    private static Playback Probe(string path, double? expectedSeconds = null)
    {
        (long Length, DateTime Modified)? stamp = null;
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists || file.Length < 44) return Playback.Unknown;
            stamp = (file.Length, file.LastWriteTimeUtc);
            if (expectedSeconds == null && Playable.TryGetValue(path, out var cached)
                && cached.Length == stamp.Value.Length && cached.Modified == stamp.Value.Modified)
                return cached.Ok ? Playback.Match : Playback.Unknown;
            bool wav = path.EndsWith(".wav", StringComparison.OrdinalIgnoreCase);
            if (!wav) EnsureMediaFoundation();
            using WaveStream reader = wav ? new WaveFileReader(path) : new MediaFoundationReader(path);
            var declared = reader.TotalTime.TotalSeconds;
            if (declared <= 0 || reader.WaveFormat.AverageBytesPerSecond <= 0)
            {
                if (expectedSeconds == null) Playable[path] = (stamp.Value.Length, stamp.Value.Modified, false);
                return Playback.Unknown;
            }
            var buffer = new byte[32768];
            long decoded = reader.Read(buffer, 0, buffer.Length);
            if (decoded <= 0)
            {
                if (expectedSeconds == null) Playable[path] = (stamp.Value.Length, stamp.Value.Modified, false);
                return Playback.Unknown;
            }
            if (expectedSeconds is { } expected)
            {
                int read;
                while ((read = reader.Read(buffer, 0, buffer.Length)) > 0) decoded += read;
                var seconds = decoded / (double)reader.WaveFormat.AverageBytesPerSecond;
                // AAC encoders pad the final frame and may include priming samples.
                var tolerance = wav ? 0.001 : Math.Min(0.25, expected * 0.35);
                if (Math.Abs(seconds - declared) > tolerance) return Playback.Unknown;
                if (seconds < expected - tolerance) return Playback.Shorter;
                if (seconds > expected + tolerance) return Playback.Longer;
            }
            else Playable[path] = (stamp.Value.Length, stamp.Value.Modified, true);
            return Playback.Match;
        }
        catch (Exception e)
        {
            if (expectedSeconds == null && stamp is { } s && e is not (IOException or UnauthorizedAccessException))
                Playable[path] = (s.Length, s.Modified, false);
            return Playback.Unknown;
        }
    }

    // If cleanup left just the short channel, the existing mix may be much longer. A file we can't
    // verify must survive replacement as a separate backup; never treat it as proof of a save.
    private static bool HasCompleteMix(string dir, double duration, out string? unverified)
    {
        unverified = null;
        var shortFile = false;
        foreach (var name in new[] { CompressedName, FallbackName })
        {
            var path = Path.Combine(dir, name);
            try { if (new FileInfo(path).Length == 0) continue; }
            catch (FileNotFoundException) { continue; }
            switch (Probe(path, duration))
            {
                case Playback.Match or Playback.Longer when !shortFile && unverified == null: return true;
                case Playback.Shorter: shortFile = true; break;
                case Playback.Unknown when unverified == null: unverified = path; break;
                default: throw new InvalidDataException("Cannot confirm the existing recording.");
            }
        }
        return false;
    }

    public static long AudioBytes(SessionStore store, string sessionId)
    {
        var path = FindAudioPath(store, sessionId);
        if (path == null) return 0;
        try { return new FileInfo(path).Length; }
        catch { return 0; }
    }

    /// Cheap presence hint for list rows only, never a commit/recovery decision.
    /// Respects cached decode failures and verifies uncommitted files once so a corrupt half-written
    /// audio.m4a (from an interrupted legacy encode) never falsely shows "有录音" in the sidebar.
    public static bool HasAudioFile(SessionStore store, string sessionId)
    {
        var dir = store.Folder(sessionId);
        var committed = store.Get(sessionId)?.HasAudio == true;
        var hasCandidate = false;
        foreach (var name in new[] { CompressedName, FallbackName })
        {
            var path = Path.Combine(dir, name);
            FileInfo file;
            try
            {
                file = new FileInfo(path);
                if (!file.Exists || file.Length <= 44) continue;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
            hasCandidate = true;
            if (Playable.TryGetValue(path, out var cached)
                && cached.Length == file.Length && cached.Modified == file.LastWriteTimeUtc)
            {
                if (cached.Ok) return true;
                continue;
            }
            if (committed) return true;
        }
        return hasCandidate && FindAudioPath(store, sessionId) != null;
    }

    /// True when either the recordings staging folder exists or any closed session still has an
    /// orphaned `.mix-tmp.wav` left behind by an interrupted encode.
    public static bool HasPendingRecovery(SessionStore store, string recordingsDir)
    {
        if (Directory.Exists(recordingsDir)) return true;
        foreach (var s in store.All)
        {
            if (s.Id == store.LiveId) continue;
            if (File.Exists(Path.Combine(store.Folder(s.Id), MixTempName))) return true;
        }
        return false;
    }

    public static (int SessionsWithAudio, long TotalBytes) StorageStats(SessionStore store) => StorageStats(store, out _);

    public static (int SessionsWithAudio, long TotalBytes) StorageStats(SessionStore store, out string[] sessionIds)
    {
        var ids = new List<string>();
        long total = 0;
        foreach (var s in store.All)
        {
            if (s.Id == store.LiveId) continue;
            var bytes = AudioBytes(store, s.Id);
            if (bytes > 0) { ids.Add(s.Id); total += bytes; }
        }
        sessionIds = ids.ToArray();
        return (ids.Count, total);
    }

    public static string FormatSize(long bytes)
    {
        if (bytes <= 0) return "0 B";
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F0} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024):F1} MB";
        return $"{bytes / (1024.0 * 1024 * 1024):F2} GB";
    }

    /// Mixes up to two 16 kHz mono 16-bit PCM WAV files into one compact M4A inside the session folder.
    public static bool SaveFromChannels(SessionStore store, string sessionId, string?[] wavPaths) =>
        SaveFromChannels(store, sessionId, wavPaths, null);

    internal static bool SaveFromChannels(SessionStore store, string sessionId, string?[] wavPaths, PendingRecording? pending,
        string? unverified = null)
    {
        var inputs = wavPaths.OfType<string>().ToArray();
        if (inputs.Length is < 1 or > 2) return false;
        return Save(store, sessionId, MixTempName, mixed =>
        {
            // Don't quietly lose a missing, busy or malformed second channel.
            var expected = inputs.Max(path => { using var r = new RecordingReader(path); return r.Seconds; });
            if (inputs.Length == 1) File.Copy(inputs[0], mixed, true);
            else MixTwoMono16Wavs(inputs[0], inputs[1], mixed);
            return expected;
        }, pending, unverified);
    }

    /// Saves 16 kHz mono float samples (e.g. from imported audio/video) into compact M4A.
    public static bool SaveFromSamples(SessionStore store, string sessionId, float[] samples, int sampleRate = 16000) =>
        samples.Length > 0 && Save(store, sessionId, ".import-tmp.wav", temp =>
        {
            using var writer = new WaveFileWriter(temp, new WaveFormat(sampleRate, 16, 1));
            writer.WriteSamples(samples, 0, samples.Length);
            return samples.Length / (double)sampleRate;
        });

    /// Saves an imported audio/video file's audio track as compact mono M4A inside the session folder.
    public static bool SaveFromMediaFile(SessionStore store, string sessionId, string sourceFile) =>
        File.Exists(sourceFile) && Save(store, sessionId, ".import-media-tmp.wav", temp =>
        {
            EnsureMediaFoundation();
            using var reader = new MediaFoundationReader(sourceFile);
            var format = reader.WaveFormat;
            var resampler = new Resampler(format.SampleRate, 16000);
            var block = Math.Max(1, (int)format.BlockAlign);
            var raw = new byte[Math.Max(block, format.AverageBytesPerSecond / 2 / block * block)];
            using var writer = new WaveFileWriter(temp, new WaveFormat(16000, 16, 1));
            int read;
            while ((read = reader.Read(raw, 0, raw.Length)) > 0)
            {
                var mono = resampler.Process(Resampler.ToMonoFloat(raw, read, format));
                writer.WriteSamples(mono, 0, mono.Length);
            }
            return writer.Length / 32000.0;
        });

    private static bool Save(SessionStore store, string id, string tempName, Func<string, double> writeWav,
        PendingRecording? pending = null, string? unverified = null)
    {
        if (store.Get(id) == null) return false;
        var claim = pending ?? PendingRecording.Claim(store.RecordingDirectory, id, PendingRecording.Keep);
        if (claim == null) return false;
        var dir = store.Folder(id);
        var wav = Path.Combine(dir, tempName);
        var aac = Path.Combine(dir, ".encode-tmp.m4a");
        try
        {
            if (claim.Cancelled) return false;
            var seconds = writeWav(wav);
            if (seconds <= 0 || Probe(wav, seconds) != Playback.Match) return false;
            var compressed = TryEncode(wav, aac, seconds);
            return Publish(store, id, claim, () =>
            {
                // Do not mistake an occupied target for a codec failure and switch formats.
                var target = Path.Combine(dir, compressed ? CompressedName : FallbackName);
                var other = Path.Combine(dir, compressed ? FallbackName : CompressedName);
                var ready = compressed ? aac : wav;
                var backup = unverified == null ? null : Path.Combine(dir, $".audio-backup-{Guid.NewGuid():N}{Path.GetExtension(unverified)}");
                if (unverified == target) File.Replace(ready, target, backup);
                else
                {
                    if (unverified == other) File.Move(other, backup!);
                    File.Move(ready, target, true);
                }
                Playable.TryRemove(target, out _);
                if (File.Exists(other)) File.Delete(other);
            });
        }
        catch (Exception e)
        {
            Log.Debug($"audio store: save failed {e.GetType().Name}");
            return false;
        }
        finally
        {
            PendingRecording.TryDelete(wav);
            PendingRecording.TryDelete(aac);
            if (pending == null) claim.Release(false);
        }
    }

    private static bool SaveFromExistingMix(SessionStore store, string id, string mixPath, double seconds,
        PendingRecording claim, string? unverified)
    {
        if (store.Get(id) == null || claim.Cancelled) return false;
        var dir = store.Folder(id);
        var aac = Path.Combine(dir, ".encode-tmp.m4a");
        try
        {
            if (seconds <= 0 || Probe(mixPath, seconds) != Playback.Match) return false;
            var compressed = TryEncode(mixPath, aac, seconds);
            return Publish(store, id, claim, () =>
            {
                var target = Path.Combine(dir, compressed ? CompressedName : FallbackName);
                var other = Path.Combine(dir, compressed ? FallbackName : CompressedName);
                var ready = compressed ? aac : mixPath;
                var backup = unverified == null ? null : Path.Combine(dir, $".audio-backup-{Guid.NewGuid():N}{Path.GetExtension(unverified)}");
                if (unverified == target)
                {
                    if (compressed) File.Replace(ready, target, backup);
                    else
                    {
                        File.Move(target, backup!);
                        File.Copy(ready, target, true);
                    }
                }
                else
                {
                    if (unverified == other) File.Move(other, backup!);
                    if (compressed) File.Move(ready, target, true);
                    else File.Copy(ready, target, true);
                }
                Playable.TryRemove(target, out _);
                if (File.Exists(other)) File.Delete(other);
            });
        }
        catch (Exception e)
        {
            Log.Debug($"audio store: orphan mix recovery failed {e.GetType().Name}");
            return false;
        }
        finally
        {
            PendingRecording.TryDelete(aac);
        }
    }

    private static bool Publish(SessionStore store, string id, PendingRecording claim, Action? replace = null)
    {
        var published = false;
        // Mutate serializes the short rename with deletion. Encoding and decoding stay outside it.
        store.Mutate(id, s =>
        {
            if (claim.Cancelled) return;
            replace?.Invoke();
            s.HasAudio = published = true;
        });
        return published && store.TrySaveNow(id) && !claim.Cancelled;
    }

    private static bool TryEncode(string wav, string aac, double seconds)
    {
        try
        {
            EnsureMediaFoundation();
            using var reader = new WaveFileReader(wav);
            try { MediaFoundationEncoder.EncodeToAac(reader, aac, 48000); }
            catch
            {
                File.Delete(aac);
                reader.Position = 0;
                using var resampled = new MediaFoundationResampler(reader, new WaveFormat(44100, 16, 1)) { ResamplerQuality = 40 };
                MediaFoundationEncoder.EncodeToAac(resampled, aac, 64000);
            }
            return Probe(aac, seconds) == Playback.Match;
        }
        catch (Exception e)
        {
            Log.Debug($"audio store: AAC encode failed ({e.GetType().Name}), falling back to verified WAV");
            return false;
        }
    }

    private static void MixTwoMono16Wavs(string pathA, string pathB, string outputPath)
    {
        using var a = new WaveFileReader(pathA);
        using var b = new WaveFileReader(pathB);
        var format = a.WaveFormat;
        using var writer = new WaveFileWriter(outputPath, format);
        var bufA = new byte[32768];
        var bufB = new byte[32768];
        var outBuf = new byte[32768];
        while (true)
        {
            var na = a.Read(bufA, 0, bufA.Length);
            var nb = b.Read(bufB, 0, bufB.Length);
            var n = Math.Max(na, nb);
            if (n <= 0) break;
            for (var i = 0; i + 1 < n; i += 2)
            {
                int sa = i + 1 < na ? BitConverter.ToInt16(bufA, i) : 0;
                int sb = i + 1 < nb ? BitConverter.ToInt16(bufB, i) : 0;
                var sum = Math.Clamp(sa + sb, short.MinValue, short.MaxValue);
                outBuf[i] = (byte)sum;
                outBuf[i + 1] = (byte)(sum >> 8);
            }
            writer.Write(outBuf, 0, n);
        }
    }

    /// Deletes only the audio file(s) of a meeting while keeping transcript & notes intact.
    public static long DeleteAudio(SessionStore store, string sessionId)
    {
        long freed = 0;
        store.Mutate(sessionId, s =>
        {
            if (store.LiveId == sessionId) throw new InvalidOperationException("The live recording cannot be deleted.");
            store.DiscardPendingRecording(sessionId);
            var dir = store.Folder(sessionId);
            string[] backups = Directory.Exists(dir) ? Directory.GetFiles(dir, ".audio-backup-*") : [];
            foreach (var path in backups
                .Append(Path.Combine(dir, CompressedName))
                .Append(Path.Combine(dir, FallbackName))
                .Append(Path.Combine(dir, MixTempName))
                .Append(Path.Combine(dir, ".encode-tmp.m4a")))
            {
                if (!File.Exists(path)) continue;
                var len = new FileInfo(path).Length;
                File.Delete(path);
                Playable.TryRemove(path, out _);
                freed += len;
            }
            s.HasAudio = false;
        });
        store.TrySaveNow(sessionId);
        return freed;
    }

    /// Bulk-deletes meeting audio files (all, or older than `olderThanDays`), preserving transcripts & notes.
    public static (int DeletedCount, long FreedBytes) DeleteAllAudio(SessionStore store, int? olderThanDays = null,
        IReadOnlyCollection<string>? sessionIds = null)
    {
        var confirmed = sessionIds?.ToHashSet(StringComparer.Ordinal);
        var cutoff = olderThanDays is { } d ? DateTime.UtcNow.AddDays(-d) : (DateTime?)null;
        var count = 0;
        long freed = 0;
        foreach (var s in store.All)
        {
            if (s.Id == store.LiveId) continue;
            if (cutoff != null && s.StartedAt.ToUniversalTime() > cutoff.Value) continue;
            if (confirmed != null && !confirmed.Contains(s.Id)) continue;
            if (FindAudioPath(store, s.Id) == null) continue;
            try
            {
                var bytes = DeleteAudio(store, s.Id);
                if (bytes > 0) { count++; freed += bytes; }
            }
            catch (Exception e)
            {
                Log.Debug($"audio store: delete failed for {s.Id}: {e.Message}");
            }
        }
        return (count, freed);
    }

    /// Computes normalized RMS peaks (0.14..1.0) and duration for rendering the playback waveform.
    public static (double[] Bars, TimeSpan Duration) SampleWaveform(string audioPath, int barCount = 64)
    {
        var bars = new double[barCount];
        try
        {
            using var reader = new MediaFoundationReader(audioPath);
            var duration = reader.TotalTime;
            var sp = reader.ToSampleProvider();
            var channels = sp.WaveFormat.Channels;
            var totalSamples = Math.Max(1L, (long)(duration.TotalSeconds * sp.WaveFormat.SampleRate * channels));
            var bucketSize = Math.Max(1L, totalSamples / barCount);
            var buffer = new float[16384];
            long seen = 0;
            var sums = new double[barCount];
            var counts = new long[barCount];
            int read;
            while ((read = sp.Read(buffer, 0, buffer.Length)) > 0)
            {
                for (var i = 0; i < read; i++)
                {
                    var idx = (int)Math.Min(barCount - 1, seen / bucketSize);
                    var v = buffer[i];
                    sums[idx] += v * v;
                    counts[idx]++;
                    seen++;
                }
            }
            double maxRms = 0.001;
            for (var i = 0; i < barCount; i++)
            {
                bars[i] = counts[i] > 0 ? Math.Sqrt(sums[i] / counts[i]) : 0;
                if (bars[i] > maxRms) maxRms = bars[i];
            }
            for (var i = 0; i < barCount; i++)
                bars[i] = Math.Clamp(0.14 + 0.86 * Math.Pow(bars[i] / maxRms, 0.72), 0.14, 1.0);
            return (bars, duration);
        }
        catch (Exception e)
        {
            Log.Debug($"audio store: waveform sample failed {e.Message}");
            for (var i = 0; i < barCount; i++) bars[i] = 0.25 + 0.35 * Math.Abs(Math.Sin(i * 0.45));
            return (bars, TimeSpan.Zero);
        }
    }

    public sealed record RecoveryReport(int RecoveredCount, List<string> SessionIds)
    {
        public List<string> FailedSessionIds { get; init; } = [];
        public int FailedCount => FailedSessionIds.Count;
    }

    /// Repairs a PCM WAV file whose RIFF/data chunk sizes stayed 0 because the process crashed before Dispose().
    /// Returns true if the file holds at least 0.5 s of valid audio (16 kHz 16-bit mono = 16000 bytes).
    public static bool RepairTruncatedWavHeader(string wavPath) => RepairHeader(wavPath, 16000);

    private static bool RepairHeader(string wavPath, int minBytes)
    {
        if (!File.Exists(wavPath)) return false;
        try
        {
            using var fs = new FileStream(wavPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            var len = fs.Length;
            if (len < 44) return false;

            var probe = new byte[(int)Math.Min(len, 4096)];
            var read = fs.Read(probe, 0, probe.Length);
            if (read < 44) return false;
            if (probe[0] != 'R' || probe[1] != 'I' || probe[2] != 'F' || probe[3] != 'F'
                || probe[8] != 'W' || probe[9] != 'A' || probe[10] != 'V' || probe[11] != 'E')
                return false;

            // Locate the "data" subchunk header (usually at byte 36 for standard PCM).
            var dataOffset = -1;
            var pos = 12;
            while (pos + 8 <= read)
            {
                if (probe[pos] == 'd' && probe[pos + 1] == 'a' && probe[pos + 2] == 't' && probe[pos + 3] == 'a')
                {
                    dataOffset = pos;
                    break;
                }
                var subSize = BitConverter.ToInt32(probe, pos + 4);
                if (subSize < 0 || pos + 8L + subSize > read) break;
                pos += 8 + subSize + (subSize & 1);
            }
            if (dataOffset < 0) return false;

            var payloadStart = dataOffset + 8L;
            var rawDataLen = len - payloadStart;
            rawDataLen -= rawDataLen & 1; // align to 16-bit sample boundary
            if (rawDataLen < minBytes || payloadStart + rawDataLen - 8 > uint.MaxValue) return false;

            var expectedRiff = (uint)Math.Min(uint.MaxValue, payloadStart + rawDataLen - 8);
            var expectedData = (uint)Math.Min(uint.MaxValue, rawDataLen);
            var currentRiff = BitConverter.ToUInt32(probe, 4);
            var currentData = BitConverter.ToUInt32(probe, dataOffset + 4);

            if (currentRiff != expectedRiff || currentData != expectedData)
            {
                fs.Position = 4;
                fs.Write(BitConverter.GetBytes(expectedRiff), 0, 4);
                fs.Position = dataOffset + 4;
                fs.Write(BitConverter.GetBytes(expectedData), 0, 4);
                fs.Flush(flushToDisk: true);
            }
            return true;
        }
        catch (Exception e)
        {
            Log.Debug($"audio store: wav header repair failed ({wavPath}): {e.Message}");
            return false;
        }
    }

    public static RecoveryReport RecoverInterruptedRecordings(SessionStore store, string recordingsDir) =>
        RecoverInterruptedRecordings(store, recordingsDir, recoverLegacy: true, onStatus: null);

    /// Old releases mixed both uses in the root. When consent is uncertain leave those files alone.
    public static RecoveryReport RecoverInterruptedRecordings(SessionStore store, string recordingsDir, bool recoverLegacy) =>
        RecoverInterruptedRecordings(store, recordingsDir, recoverLegacy, onStatus: null);

    /// Recovers both staged raw channels in `recordingsDir` and orphaned `.mix-tmp.wav` files left
    /// inside session folders by an interrupted encode (including legacy versions that wrote directly
    /// to `audio.m4a`).
    public static RecoveryReport RecoverInterruptedRecordings(SessionStore store, string recordingsDir, bool recoverLegacy,
        Action<string, RecordingStatus>? onStatus)
    {
        store.RecordingDirectory = recordingsDir;
        var recovered = new List<string>();
        var failed = new List<string>();
        foreach (var kind in new[] { PendingRecording.Review, PendingRecording.Keep, "" })
        {
            var dir = Path.Combine(recordingsDir, kind);
            if (!Directory.Exists(dir)) continue;
            string[] files;
            try { files = Directory.GetFiles(dir, "*.wav"); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Log.Debug($"audio: recovery scan failed {e.GetType().Name}");
                failed.Add("");
                continue;
            }
            var ids = files.Select(p => Path.GetFileNameWithoutExtension(p))
                .Select(s => s.EndsWith("-mic", StringComparison.OrdinalIgnoreCase) ? s[..^4] : s)
                .Distinct(StringComparer.OrdinalIgnoreCase);
            foreach (var id in ids)
            {
                if (string.IsNullOrWhiteSpace(id) || id is "." or ".." || store.LiveId == id) continue;
                var item = PendingRecording.Claim(recordingsDir, id, kind);
                if (item == null) continue;
                bool clean = false;
                try
                {
                    if (store.LiveId == id || item.Cancelled) continue;
                    if (kind == PendingRecording.Review) { clean = true; continue; }
                    if (kind == "" && !recoverLegacy) continue;
                    // Re-read under the claim: another attempt or an explicit delete may have won.
                    var paths = item.Channels.Where(File.Exists).ToArray();
                    if (paths.Length == 0) continue;
                    var duration = InspectChannels(paths);
                    if (duration <= 0) { clean = true; continue; }
                    var start = File.GetCreationTimeUtc(paths[0]);
                    var title = $"[已恢复] 异常中断录音 {start.ToLocalTime():M月d日 HH:mm}";
                    if (store.CreateRecoveredAudioSession(id, title, start, duration, item) == null)
                        throw new IOException("Cannot recover the recording into this session.");

                    var complete = HasCompleteMix(store.Folder(id), duration, out var unverified);
                    var alreadySaved = complete && store.Get(id)?.HasAudio == true;
                    if (!complete) onStatus?.Invoke(id, RecordingStatus.Saving);
                    clean = complete ? Publish(store, id, item) : SaveFromChannels(store, id, paths, item, unverified);
                    if (clean && !alreadySaved) recovered.Add(id);
                    if (clean) onStatus?.Invoke(id, RecordingStatus.Saved);
                    if (!clean && !item.Cancelled) failed.Add(id);
                    if (!clean && !item.Cancelled) onStatus?.Invoke(id, RecordingStatus.RetryPending);
                }
                catch (Exception e)
                {
                    if (!item.Cancelled) failed.Add(id);
                    if (!item.Cancelled) onStatus?.Invoke(id, RecordingStatus.RetryPending);
                    Log.Debug($"audio: recovery failed {e.GetType().Name}");
                }
                finally { item.Release(clean); }
            }
            // Only remove an empty legacy root. Capture may be between creating a keep/review
            // directory and opening its first channel on another thread.
            if (kind == "")
                try { Directory.Delete(dir, recursive: false); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        RecoverOrphanedSessionMixes(store, recordingsDir, recovered, failed, onStatus);
        return new RecoveryReport(recovered.Count, recovered) { FailedSessionIds = failed };
    }

    private static void RecoverOrphanedSessionMixes(SessionStore store, string recordingsDir,
        List<string> recovered, List<string> failed, Action<string, RecordingStatus>? onStatus)
    {
        var seen = new HashSet<string>(recovered, StringComparer.OrdinalIgnoreCase);
        foreach (var id in failed) seen.Add(id);
        foreach (var session in store.All)
        {
            var id = session.Id;
            if (string.IsNullOrWhiteSpace(id) || store.LiveId == id || !seen.Add(id)) continue;
            var dir = store.Folder(id);
            var mixPath = Path.Combine(dir, MixTempName);
            if (!File.Exists(mixPath)) continue;
            var item = PendingRecording.Claim(recordingsDir, id, PendingRecording.Keep);
            if (item == null) continue;
            var clean = false;
            try
            {
                if (store.LiveId == id || !File.Exists(mixPath)) continue;
                if (item.Cancelled)
                {
                    PendingRecording.TryDelete(mixPath);
                    clean = true;
                    continue;
                }
                var duration = InspectChannels([mixPath]);
                if (duration <= 0)
                {
                    PendingRecording.TryDelete(mixPath);
                    clean = true;
                    continue;
                }
                var complete = HasCompleteMix(dir, duration, out var unverified);
                var alreadySaved = complete && store.Get(id)?.HasAudio == true;
                if (!complete) onStatus?.Invoke(id, RecordingStatus.Saving);
                clean = complete
                    ? Publish(store, id, item)
                    : SaveFromExistingMix(store, id, mixPath, duration, item, unverified);
                if (clean)
                {
                    PendingRecording.TryDelete(mixPath);
                    if (!alreadySaved) recovered.Add(id);
                    onStatus?.Invoke(id, RecordingStatus.Saved);
                }
                else if (!item.Cancelled)
                {
                    failed.Add(id);
                    onStatus?.Invoke(id, RecordingStatus.RetryPending);
                }
            }
            catch (Exception e)
            {
                if (!item.Cancelled)
                {
                    failed.Add(id);
                    onStatus?.Invoke(id, RecordingStatus.RetryPending);
                }
                Log.Debug($"audio: orphan mix recovery failed {e.GetType().Name}");
            }
            finally { item.Release(clean); }
        }
    }

    private static double InspectChannels(string[] paths)
    {
        var audible = false;
        var seconds = 0d;
        var buffer = new byte[32768];
        foreach (var path in paths)
        {
            // An unused mic is a valid zero-length channel; a busy or unreadable one isn't.
            if (!RepairHeader(path, 0)) throw new InvalidDataException();
            using var reader = new WaveFileReader(path);
            var format = reader.WaveFormat;
            if (format.Encoding != WaveFormatEncoding.Pcm || format.Channels != 1 ||
                format.SampleRate != 16000 || format.BitsPerSample != 16) throw new InvalidDataException();
            seconds = Math.Max(seconds, reader.TotalTime.TotalSeconds);
            var signal = new RecordingSignal();
            int read;
            while (!audible && (read = reader.Read(buffer, 0, buffer.Length)) > 0)
            {
                signal.Add(buffer.AsSpan(0, read));
                audible = signal.HasAudio;
            }
        }
        return audible ? seconds : 0;
    }
}
