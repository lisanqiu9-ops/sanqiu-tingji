using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SanqiuTingji;

/// One recognized line. Field names match Cicada's session.json so records stay interchangeable.
public sealed class TranscriptLine
{
    public string Id { get; set; } = "";
    /// Seconds from the start of the session.
    public double T { get; set; }
    // System.Text.Json otherwise retains three fresh strings on every loaded line.
    // Share only known protocol constants, never intern a user's text or custom tags.
    private string speaker = "them", srcLang = "auto", dstLang = "zh-CN";
    /// "them" (system audio) or "me" (microphone).
    public string Speaker { get => speaker; set => speaker = value switch { "them" => "them", "me" => "me", _ => value }; }
    public string Src { get; set; } = "";
    public string? Dst { get; set; }
    public string SrcLang { get => srcLang; set => srcLang = LanguageTag(value); }
    public string DstLang { get => dstLang; set => dstLang = LanguageTag(value); }
    private static string LanguageTag(string value) => value switch
    {
        "auto" => "auto", "zh-CN" => "zh-CN", "zh" => "zh", "en" => "en", "ja" => "ja", "ko" => "ko", _ => value,
    };
    public int? Voice { get; set; }
    /// Seconds from the start of the session at which the line ended (not in Cicada's format).
    public double? End { get; set; }
    /// Words the user's glossary corrected in `Src` (not in Cicada's format; absent when none).
    public List<LineFix>? Fixes { get; set; }
    /// Original speech-recognition text saved before AI contextual polishing (null when untouched; enables 1-click restore).
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RawSrc { get; set; }
    /// Optional provenance; older records have neither field.
    public TranscriptPolish.PolishStamp? Polish { get; set; }
    public bool? ManuallyEdited { get; set; }

    internal TranscriptLine Clone()
    {
        var copy = (TranscriptLine)MemberwiseClone();
        copy.Fixes = Fixes?.Select(f => new LineFix { From = f.From, To = f.To }).ToList();
        return copy;
    }
}

/// A word the glossary corrected in a line: recognized as `From`, written `To`.
public sealed class LineFix
{
    public string From { get; set; } = "";
    public string To { get; set; } = "";

    /// The corrections still visible in the final text (cleanup may have dropped a piece), one per pair.
    public static List<LineFix>? Kept(IReadOnlyList<TermFix>? fixes, string text)
    {
        if (fixes == null) return null;
        var kept = fixes.Where(f => f.To.Length > 0 && text.Contains(f.To))
            .Select(f => (f.From, f.To)).Distinct().Select(p => new LineFix { From = p.From, To = p.To }).ToList();
        return kept.Count > 0 ? kept : null;
    }

    /// Both lists together, without repeats.
    public static List<LineFix>? Merge(List<LineFix>? a, IReadOnlyList<LineFix>? b)
    {
        if (b == null || b.Count == 0) return a;
        var all = (a ?? []).Concat(b).GroupBy(f => (f.From, f.To)).Select(g => g.First()).ToList();
        return all.Count > 0 ? all : null;
    }
}

/// One manual note jotted by the user during or after a meeting.
public sealed class UserNote
{
    public string Id { get; set; } = "";
    /// Optional seconds from the start of the session when jotted live; null for post-meeting notes.
    public double? T { get; set; }
    public string Text { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }

    public UserNote Clone() => new()
    {
        Id = Id, T = T, Text = Text, CreatedAt = CreatedAt, UpdatedAt = UpdatedAt,
    };
}

public sealed class Session
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public DateTime StartedAt { get; set; }
    public DateTime? EndedAt { get; set; }
    /// When this meeting was added/imported into the app (UTC); older records fall back to StartedAt.
    public DateTime? CreatedAt { get; set; }
    [JsonIgnore] public DateTime AddedAt => (CreatedAt ?? StartedAt).ToUniversalTime();
    public List<TranscriptLine> Lines { get; set; } = [];
    /// User's own notes jotted during or after the meeting (absent in JSON when empty).
    public List<UserNote>? UserNotes { get; set; }
    [JsonIgnore] public bool HasContent => Lines.Count > 0 || (UserNotes is { Count: > 0 });
    public bool HasAudio { get; set; }
    public MeetingNotes? Notes { get; set; }
    public bool? Renamed { get; set; }
    /// The notes template picked for this meeting; nil follows the default.
    public string? TemplateId { get; set; }
    /// Names the user gave voices, keyed by voice id. An empty name means "not the AI's guess": the
    /// voice shows as 发言人 N.
    public Dictionary<string, string>? VoiceNames { get; set; }
    /// Names the AI read from the conversation, keyed by voice id; shown until the user says otherwise.
    public Dictionary<string, VoiceGuess>? VoiceGuesses { get; set; }

    /// Accepted audio time, excluding manual breaks; absent on legacy and imported sessions.
    public double? RecordedSeconds { get; set; }
    [JsonIgnore] public TimeSpan Duration => RecordedSeconds is { } t && double.IsFinite(t) && t >= 0 && t < TimeSpan.MaxValue.TotalSeconds
        ? TimeSpan.FromSeconds(t) : (EndedAt ?? DateTime.UtcNow).ToUniversalTime() - StartedAt.ToUniversalTime();

    /// The user's own title, else the date and the name the notes gave the meeting, else "会议 11月1日 14:30".
    [JsonIgnore]
    public string DisplayTitle
    {
        get
        {
            if (Renamed ?? !Title.StartsWith("会议 ")) return Title;
            var name = Notes?.Title;
            if (string.IsNullOrEmpty(name)) return Title;
            var local = StartedAt.ToLocalTime();
            return (local.Year == DateTime.Now.Year ? local.ToString("M月d日") : local.ToString("yyyy年M月d日")) + " " + name;
        }
    }

    public static string DefaultTitle(DateTime date) => "会议 " + date.ToLocalTime().ToString("M月d日 HH:mm", CultureInfo.InvariantCulture);
}

/// Dates as Swift's `.iso8601` strategy writes and reads them: UTC, whole seconds, "Z".
public sealed class Iso8601Converter : JsonConverter<DateTime>
{
    public override DateTime Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        DateTime.Parse(reader.GetString()!, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);

    public override void Write(Utf8JsonWriter writer, DateTime value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture));
}

public static class Json
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new Iso8601Converter(), new JsonStringEnumConverter() },
        WriteIndented = false,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
}

/// One folder per meeting under %APPDATA%\SanqiuTingji\Sessions\<id>\session.json.
public sealed partial class SessionStore
{
    // All session.json writers (including notes/version transactions) and removals take
    // saveWriter before gate. Live edits only take gate, never waiting for the file write.
    private readonly object saveWriter = new();
    private readonly object gate = new();
    private readonly List<Session> sessions = [];
    private readonly string root;
    private readonly Action<string, byte[]> writeTemporary;
    private Timer? saveTimer;
    private readonly Dictionary<string, long> dirty = [];
    private readonly HashSet<string> failedSaves = [];
    private readonly HashSet<string> retryTargets = [];

    /// A rejected draft belongs to its caller, not to the transcript. Keep its intended destination
    /// when listening ends before the first successful note or recognized sentence.
    public void RetainForRetry(string id, bool retain)
    {
        lock (gate)
        {
            if (retain && LiveId == id) retryTargets.Add(id);
            else retryTargets.Remove(id);
        }
    }
    private long nextRevision;

    public string? LiveId { get; private set; }
    public event Action? Changed;
    /// Meeting id, once per run of failed saves. Rejected user-note drafts belong to the caller.
    public event Action<string>? SaveFailed;

    public bool HasUnsavedChanges { get { lock (gate) return dirty.Count != 0; } }
    public bool HasPendingSave(string id) { lock (gate) return dirty.ContainsKey(id); }
    /// Unlike a normal batching delay, this meeting has had a failed write and is still pending.
    public bool HasFailedSave(string id) { lock (gate) return failedSaves.Contains(id); }

    public SessionStore(string? rootFolder = null) : this(rootFolder, File.WriteAllBytes) { }

    internal SessionStore(string? rootFolder, Action<string, byte[]> writeTemporary)
    {
        this.writeTemporary = writeTemporary;
        root = rootFolder ?? Paths.Sessions;
        Directory.CreateDirectory(root);
        Load();
        LoadOrganization();
    }

    public string Folder(string id) => Path.Combine(root, id);

    public IReadOnlyList<Session> All
    {
        get { lock (gate) return sessions.ToList(); }
    }

    public Session? Get(string id)
    {
        lock (gate) return sessions.FirstOrDefault(s => s.Id == id);
    }

    /// A copy of a meeting's lines, safe to read while the live meeting keeps adding to it.
    public List<TranscriptLine> LinesOf(string id)
    {
        lock (gate) return sessions.FirstOrDefault(s => s.Id == id)?.Lines.ToList() ?? [];
    }

    private void Load()
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        LoadAll();
        Log.Debug($"store: {sessions.Count} meetings, {sessions.Sum(s => s.Lines.Count)} lines loaded in {watch.ElapsedMilliseconds} ms");
    }

    private void LoadAll()
    {
        var folders = Directory.GetDirectories(root);
        var loaded = new Session?[folders.Length];
        // Bound concurrent reads, including on machines with many cores. Keep directory
        // order for meetings with matching timestamps and publish only after all readers finish.
        var workers = folders.Length >= 16 ? Math.Min(2, Environment.ProcessorCount) : 1;
        Parallel.For(0, folders.Length, new ParallelOptions { MaxDegreeOfParallelism = workers }, i =>
        {
            var dir = folders[i];
            try
            {
                var file = Path.Combine(dir, "session.json");
                if (!File.Exists(file)) return;
                // Most files are UTF-8. Avoid materialising a whole UTF-16 string and then
                // transcoding it back to UTF-8 for System.Text.Json. Keep older BOM encodings.
                using var stream = File.OpenRead(file);
                var first = stream.ReadByte();
                stream.Position = 0;
                Session? s;
                if (first is 0xFF or 0xFE or 0)
                {
                    using var reader = new StreamReader(stream, detectEncodingFromByteOrderMarks: true);
                    s = JsonSerializer.Deserialize<Session>(reader.ReadToEnd(), Json.Options);
                }
                else s = JsonSerializer.Deserialize<Session>(stream, Json.Options);
                if (s == null) return;
                if (s.CreatedAt == null)
                {
                    // Legacy sessions saved before CreatedAt existed: recover when they were added
                    // from the session folder's creation timestamp so "最近添加" vs "会议时间" sorting works.
                    var dirCreated = Directory.GetCreationTimeUtc(dir);
                    if (dirCreated.Year >= 2020 && dirCreated <= DateTime.UtcNow.AddDays(1))
                        s.CreatedAt = dirCreated;
                }
                s.EndedAt ??= s.Lines.Count > 0 ? s.StartedAt.AddSeconds(s.Lines[^1].T + 5) : s.StartedAt;
                loaded[i] = s;
            }
            catch (Exception e)
            {
                Log.Debug($"store: could not read {Path.GetFileName(dir)}: {e.GetType().Name}");
            }
        });
        sessions.AddRange(loaded.OfType<Session>());
        sessions.Sort((a, b) => b.StartedAt.CompareTo(a.StartedAt));
    }

    public Session Begin()
    {
        var now = DateTime.UtcNow;
        var s = new Session
        {
            Id = now.ToLocalTime().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture),
            Title = Session.DefaultTitle(now),
            StartedAt = now,
            CreatedAt = now,
        };
        lock (saveWriter)
        {
            // Don't reuse a just-removed id until its folder has been cleared.
            lock (gate)
                while (sessions.Any(x => x.Id == s.Id)) s.Id += "b";
            Directory.CreateDirectory(Folder(s.Id));
            lock (gate)
            {
                sessions.Insert(0, s);
                LiveId = s.Id;
            }
        }
        Changed?.Invoke();
        return s;
    }

    /// `at`: when the meeting really ended, for one that ended by itself after a hang-up or silence.
    /// `keepAudio` retains a textless meeting; the recorder sets HasAudio after committing the audio.
    public void End(DateTime? at = null, double? recordedSeconds = null, bool keepAudio = false)
    {
        string id;
        bool discard;
        var notifyFailure = false;
        lock (saveWriter)
        {
            lock (gate)
            {
                if (LiveId is not { } live) return;
                id = live;
                LiveId = null;
                var s = sessions.FirstOrDefault(x => x.Id == id);
                if (s == null) return;
                var now = DateTime.UtcNow;
                s.RecordedSeconds = recordedSeconds;
                s.EndedAt = at is { } a ? new DateTime(Math.Min(now.Ticks, Math.Max(s.StartedAt.Ticks, a.ToUniversalTime().Ticks)), DateTimeKind.Utc) : now;
                var awaitingRetry = retryTargets.Remove(id);
                discard = !s.HasContent && !keepAudio && !awaitingRetry;
                if (discard)
                {
                    RemoveSessionLocked(id);
                    try { RemoveOrganization(id); }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
                    {
                        // Ending capture must still notify listeners if sidecar cleanup needs a retry.
                        Log.Debug($"store: organization cleanup failed {error.GetType().Name}");
                    }
                }
            }
            if (discard)
            {
                try { Directory.Delete(Folder(id), true); } catch { }
            }
            else TrySaveLocked(id, onlyPending: false, out notifyFailure, out _);
        }
        if (notifyFailure) SaveFailed?.Invoke(id);
        Changed?.Invoke();
    }

    /// Run only the in-memory change in the callback; call any disk writers after Mutate returns.
    public void Mutate(string id, Action<Session> change)
    {
        lock (gate)
        {
            var s = sessions.FirstOrDefault(x => x.Id == id);
            if (s == null) return;
            change(s);
            dirty[id] = ++nextRevision;
            ScheduleSaveLocked();
        }
        Changed?.Invoke();
    }

    public void SetNotes(string id, MeetingNotes notes) => Mutate(id, s => s.Notes = notes);

    /// The notes template for one meeting (nil: the default).
    public void SetTemplate(string id, string? templateId) => Mutate(id, s => s.TemplateId = templateId);

    public void Rename(string id, string title) => Mutate(id, s =>
    {
        s.Title = title.Trim();
        s.Renamed = true;
    });

    /// The user named a voice ("" = plain 发言人 N, turning down the AI's guess).
    public void SetVoiceName(string id, int voice, string name) => Mutate(id, s =>
    {
        s.VoiceNames ??= new();
        s.VoiceNames[voice.ToString()] = name.Trim();
    });

    /// Names multiple voices in one atomic update (used when renaming a merged speaker group).
    public void SetVoiceNames(string id, IEnumerable<int> voices, string name) => Mutate(id, s =>
    {
        s.VoiceNames ??= new();
        var trimmed = name.Trim();
        foreach (var v in voices) s.VoiceNames[v.ToString()] = trimmed;
    });

    /// A copy of a meeting's user notes, safe to read on any thread.
    public List<UserNote> UserNotesOf(string id)
    {
        lock (gate) return sessions.FirstOrDefault(s => s.Id == id)?.UserNotes?.Select(n => n.Clone()).ToList() ?? [];
    }

    /// Returns a copy only after the note is on disk. On failure the caller retains the draft.
    public UserNote? AddUserNote(string id, string text, double? atSeconds = null)
    {
        var trimmed = text?.Trim() ?? "";
        if (trimmed.Length == 0) return null;
        var note = new UserNote
        {
            Id = Guid.NewGuid().ToString("N")[..8],
            T = atSeconds is { } sec && double.IsFinite(sec) && sec >= 0 ? Math.Round(sec, 2) : null,
            Text = trimmed,
            CreatedAt = DateTime.UtcNow,
        };
        return TryEditUserNotes(id, notes => { notes.Add(note); return NoteEdit.Changed; }) ? note.Clone() : null;
    }

    public bool UpdateUserNote(string id, string noteId, string text)
    {
        var trimmed = text?.Trim() ?? "";
        if (trimmed.Length == 0) return false;
        return TryEditUserNotes(id, notes =>
        {
            if (string.IsNullOrWhiteSpace(noteId) || notes.Count(n => n.Id == noteId) != 1) return NoteEdit.Missing;
            var note = notes.First(n => n.Id == noteId);
            if (note.Text == trimmed) return NoteEdit.Unchanged;
            note.Text = trimmed;
            note.UpdatedAt = DateTime.UtcNow;
            return NoteEdit.Changed;
        });
    }

    public bool DeleteUserNote(string id, string noteId) => TryEditUserNotes(id, notes =>
    {
        if (string.IsNullOrWhiteSpace(noteId) || notes.Count(n => n.Id == noteId) != 1) return NoteEdit.Missing;
        notes.RemoveAt(notes.FindIndex(n => n.Id == noteId));
        return NoteEdit.Changed;
    });

    private enum NoteEdit { Missing, Unchanged, Changed }

    private bool TryEditUserNotes(string id, Func<List<UserNote>, NoteEdit> edit)
    {
        lock (saveWriter)
        {
            try
            {
                byte[] json;
                long revision;
                List<UserNote>? original, updated;
                lock (gate)
                {
                    var draft = SnapshotLocked(id);
                    if (draft == null) return false;
                    original = draft.UserNotes;
                    var notes = original?.Select(n => n.Clone()).ToList() ?? [];
                    var result = edit(notes);
                    if (result != NoteEdit.Changed) return result == NoteEdit.Unchanged;
                    draft.UserNotes = updated = notes.Count > 0 ? notes : null;
                    revision = dirty.GetValueOrDefault(id);
                    // Lines and generated notes in SnapshotLocked may still be edited in place.
                    json = JsonSerializer.SerializeToUtf8Bytes(draft, Json.Options);
                }

                bool Commit(string pending, string file)
                {
                    lock (gate)
                    {
                        var current = sessions.First(s => s.Id == id);
                        // A generic Mutate may have changed the notes too. Never replace that edit
                        // with the stale draft; unrelated live edits remain pending for the next save.
                        if (dirty.GetValueOrDefault(id) != revision && !SameNotes(original, current.UserNotes))
                            return false;
                        File.Move(pending, file, true);
                        current.UserNotes = updated;
                        AcknowledgeLocked(id, revision);
                        return true;
                    }
                }
                if (!WriteSessionFile(id, json, Commit)) return false;
            }
            catch (Exception e)
            {
                Log.Debug($"store: user note commit failed {e.GetType().Name}");
                return false;
            }
        }
        Changed?.Invoke();
        return true;
    }

    private static bool SameNotes(List<UserNote>? a, List<UserNote>? b)
    {
        static (string, double?, string, DateTime, DateTime?) Fields(UserNote n) =>
            (n.Id, n.T, n.Text, n.CreatedAt, n.UpdatedAt);
        return (a ?? []).Select(Fields).SequenceEqual((b ?? []).Select(Fields));
    }

    /// A snapshot of a meeting safe to read on any thread (lines and user notes copied).
    public Session? Snapshot(string id)
    {
        lock (gate) return SnapshotLocked(id);
    }

    public void Delete(string id)
    {
        var removed = false;
        try
        {
            lock (saveWriter)
            {
                lock (gate)
                {
                    RequireSession(id);
                    if (LiveId == id) throw new InvalidOperationException("The live meeting cannot be deleted.");
                    // Audio publication also renames a file under gate (Mutate). Keep removal
                    // atomic with that rename, and leave the meeting alone if deletion fails.
                    // Fail before removing the session if its pending WAV could come back on restart.
                    DiscardPendingRecording(id);
                    var folder = Folder(id);
                    if (Directory.Exists(folder)) Directory.Delete(folder, true);
                    RemoveSessionLocked(id);
                    removed = true;
                }
                lock (gate) RemoveOrganization(id);
            }
        }
        finally
        {
            if (removed) Changed?.Invoke();
        }
    }

    private void RemoveSessionLocked(string id)
    {
        sessions.RemoveAll(s => s.Id == id);
        dirty.Remove(id);
        failedSaves.Remove(id);
        ClearVersionCache(id);
    }

    // The first edit starts the clock. Neither a stream of later edits nor a failed
    // explicit save can postpone that deadline. At most one timer flush is in flight.
    private void ScheduleSaveLocked() =>
        saveTimer ??= new Timer(_ => AutoSave(), null, 2000, Timeout.Infinite);

    private void AutoSave()
    {
        try { Flush(); }
        finally
        {
            lock (gate)
            {
                saveTimer!.Dispose();
                saveTimer = null;
                if (dirty.Count != 0) ScheduleSaveLocked();
            }
        }
    }

    public void Flush()
    {
        string[] ids;
        lock (gate) ids = dirty.Keys.ToArray();
        foreach (var id in ids) TrySave(id, onlyPending: true);
    }

    public bool TryCommitNotes(string id, MeetingNotes notes, CancellationToken ct)
    {
        lock (saveWriter)
        {
            ct.ThrowIfCancellationRequested();
            var snapshot = SnapshotForGeneration(id);
            if (snapshot == null) return false;
            snapshot.Notes = notes;
            var file = Path.Combine(Folder(id), "session.json");
            var pending = file + ".notes.tmp";
            try
            {
                File.WriteAllText(pending, JsonSerializer.Serialize(snapshot, Json.Options));
                lock (gate)
                {
                    ct.ThrowIfCancellationRequested();
                    var current = sessions.FirstOrDefault(s => s.Id == id);
                    if (current == null) return false;
                    File.Move(pending, file, true);
                    current.Notes = notes;
                    // Keep concurrent unrelated edits dirty: their scheduled save uses the new notes.
                }
                SyncActiveNotesVersionLocked(id, preserveSource: false);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Log.Debug($"store: notes commit failed {e.GetType().Name}");
                return false;
            }
            finally { try { File.Delete(pending); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
        }
        Changed?.Invoke();
        return true;
    }

    public void SaveNow(string id) => TrySaveNow(id);

    /// True if this snapshot reached disk. Newer edits may still be pending.
    public bool TrySaveNow(string id) => TrySave(id, onlyPending: false);

    private bool TrySave(string id, bool onlyPending)
    {
        bool saved, notifyFailure, recovered;
        lock (saveWriter) saved = TrySaveLocked(id, onlyPending, out notifyFailure, out recovered);
        if (notifyFailure) SaveFailed?.Invoke(id);
        if (recovered) Changed?.Invoke();
        return saved;
    }

    private bool TrySaveLocked(string id, bool onlyPending, out bool notifyFailure, out bool recovered)
    {
        notifyFailure = recovered = false;
        try
        {
            byte[] json;
            long revision;
            lock (gate)
            {
                // A manual commit or deletion may have overtaken a queued timer flush.
                if (onlyPending && !dirty.ContainsKey(id)) return false;
                var s = sessions.FirstOrDefault(x => x.Id == id);
                if (s == null) return false;
                if (!dirty.TryGetValue(id, out revision)) dirty[id] = revision = ++nextRevision;
                json = JsonSerializer.SerializeToUtf8Bytes(s, Json.Options);
            }
            WriteSessionFile(id, json);
            lock (gate) recovered = AcknowledgeLocked(id, revision);
            return true;
        }
        catch (Exception e)
        {
            lock (gate)
            {
                notifyFailure = failedSaves.Add(id);
                ScheduleSaveLocked();
            }
            if (notifyFailure) Log.Debug($"store: save failed {e.GetType().Name}");
            return false;
        }
    }

    private bool AcknowledgeLocked(string id, long revision)
    {
        if (dirty.GetValueOrDefault(id) != revision) return false;
        dirty.Remove(id);
        return failedSaves.Remove(id);
    }

    // Caller holds saveWriter, not gate. Only a user-note transaction needs to guard
    // the final rename together with publication of that single field in memory.
    private bool WriteSessionFile(string id, byte[] json, Func<string, string, bool>? commit = null)
    {
        var folder = Folder(id);
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, "session.json");
        var pending = file + ".tmp";
        try
        {
            writeTemporary(pending, json);
            if (commit != null) return commit(pending, file);
            File.Move(pending, file, true);
            return true;
        }
        finally { TryDeleteQuietly(pending); }
    }
}

/// Plain text and Markdown exports of a meeting.
public static class TranscriptExport
{
    public static string Clock(double t)
    {
        var s = Math.Max(0, (int)t);
        return s >= 3600 ? $"{s / 3600}:{s % 3600 / 60:00}:{s % 60:00}" : $"{s / 60:00}:{s % 60:00}";
    }

    public static string Markdown(Session s, bool includeTranslation = true)
    {
        var sb = new System.Text.StringBuilder();
        var start = s.StartedAt.ToLocalTime();
        // Every time is a real clock time: the meeting's start plus the seconds in.
        string At(double seconds) => NotesPrompt.ClockAt(start, seconds);
        sb.AppendLine($"# {s.DisplayTitle}");
        sb.AppendLine();
        var end = s.EndedAt?.ToLocalTime();
        sb.AppendLine($"{NotesPrompt.When(start)}{(end != null ? $" – {end:HH:mm}" : "")} · 时长 {Clock(s.Duration.TotalSeconds)}");
        sb.AppendLine();
        if (s.Notes is { IsEmpty: false } written)
        {
            var n = SpeakerLabels.WithNames(written, SpeakerLabels.Names(s));
            sb.AppendLine("## 纪要");
            sb.AppendLine();
            if (n.Summary.Length > 0)
            {
                sb.AppendLine($"> {n.Summary}");
                sb.AppendLine();
            }
            if (n.Topics.Count > 0)
            {
                sb.AppendLine("### 议题");
                sb.AppendLine();
                foreach (var t in n.Topics)
                {
                    sb.AppendLine($"**{At(t.Start)} {t.Title}**");
                    if (!string.IsNullOrEmpty(t.Summary)) sb.AppendLine($"{t.Summary}");
                    for (var i = 0; i < t.Points.Count; i++)
                        sb.AppendLine($"- {t.Points[i]}{(t.PointTime(i) is { } pt ? $"（{At(pt)}）" : "")}");
                    if (t.Fishbone is { } f)
                    {
                        sb.AppendLine($"- 原因分析：{f.Question}");
                        foreach (var b in f.Branches) sb.AppendLine($"  - {b.Label}：{b.Detail}");
                    }
                    sb.AppendLine();
                }
            }
            foreach (var part in n.Parts().Where(p => p.Items.Count > 0))
            {
                sb.AppendLine($"### {part.Title}");
                sb.AppendLine();
                if (part.Style == "todo")
                {
                    // To-dos read best as a table: what, who, by when.
                    sb.AppendLine("| 事项 | 负责人 | 截止时间 |");
                    sb.AppendLine("|---|---|---|");
                    foreach (var i in part.Items) sb.AppendLine($"| {i.Text} | {i.Owner ?? "—"} | {i.Due ?? "—"} |");
                }
                else
                {
                    foreach (var i in part.Items)
                    {
                        var extra = new[] { i.Owner, i.Due }.Where(x => !string.IsNullOrEmpty(x)).ToList();
                        sb.AppendLine($"- {i.Text}{(extra.Count > 0 ? $"（{string.Join("，", extra)}）" : "")}");
                    }
                }
                sb.AppendLine();
            }
            if (n.Terms.Count > 0)
            {
                sb.AppendLine("### 人名与术语");
                sb.AppendLine();
                foreach (var t in NoteTerm.Ordered(n.Terms))
                    sb.AppendLine($"- **{t.Name}** {t.Note}{(t.Heard.Count > 0 ? $"（识别成 {string.Join("、", t.Heard)}）" : "")}");
                sb.AppendLine();
            }
        }
        sb.AppendLine("## 逐字稿");
        sb.AppendLine();
        var numbers = SpeakerLabels.Numbers(s.Lines);
        var names = SpeakerLabels.Names(s);
        foreach (var l in s.Lines)
        {
            var who = SpeakerLabels.Who(l, numbers, names);
            sb.AppendLine($"**{At(l.T)} {who}** {l.Src}  ");
            if (includeTranslation && !string.IsNullOrEmpty(l.Dst)) sb.AppendLine($"> {l.Dst}");
            sb.AppendLine();
        }
        return sb.ToString();
    }

    /// AI-summarized formal meeting minutes only (Markdown, without raw transcript).
    public static string NotesOnlyMarkdown(Session s, FormalMinutesMeta? meta = null)
    {
        meta ??= FormalMinutesMeta.FromSession(s);
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("# 会议纪要");
        sb.AppendLine();
        sb.AppendLine($"- **会议名称**：{meta.MeetingName}");
        sb.AppendLine($"- **会议时间**：{meta.MeetingTime}");
        if (!string.IsNullOrWhiteSpace(meta.Location)) sb.AppendLine($"- **会议地点**：{meta.Location}");
        if (!string.IsNullOrWhiteSpace(meta.Attendees)) sb.AppendLine($"- **参会人员**：{meta.Attendees.Replace("\r\n", "、").Replace('\n', '、')}");
        if (!string.IsNullOrWhiteSpace(meta.Host)) sb.AppendLine($"- **会议主持人**：{meta.Host}");
        sb.AppendLine();

        if (s.Notes is { IsEmpty: false } written)
        {
            var n = SpeakerLabels.WithNames(written, SpeakerLabels.Names(s));
            sb.AppendLine("## 会议议程");
            sb.AppendLine();
            if (n.Topics.Count > 0)
            {
                for (var i = 0; i < n.Topics.Count; i++)
                    sb.AppendLine($"{i + 1}. {n.Topics[i].Title}");
            }
            else if (!string.IsNullOrWhiteSpace(n.Summary))
            {
                sb.AppendLine($"1. {n.Summary}");
            }
            sb.AppendLine();

            sb.AppendLine("## 会议纪要");
            sb.AppendLine();
            if (!string.IsNullOrWhiteSpace(n.Summary))
            {
                sb.AppendLine(n.Summary);
                sb.AppendLine();
            }
            var idx = 0;
            foreach (var t in n.Topics)
            {
                idx++;
                sb.AppendLine($"### {WordExport.ChineseSectionNum(idx)}、{t.Title}");
                sb.AppendLine();
                if (!string.IsNullOrWhiteSpace(t.Summary)) sb.AppendLine(t.Summary);
                for (var i = 0; i < t.Points.Count; i++)
                    sb.AppendLine($"- {t.Points[i]}");
                if (t.Fishbone is { } f)
                {
                    sb.AppendLine($"- 原因分析：{f.Question}");
                    foreach (var b in f.Branches) sb.AppendLine($"  - {b.Label}：{b.Detail}");
                }
                sb.AppendLine();
            }
            foreach (var part in n.Parts().Where(p => p.Style != "todo" && p.Items.Count > 0))
            {
                idx++;
                sb.AppendLine($"### {WordExport.ChineseSectionNum(idx)}、{part.Title}");
                sb.AppendLine();
                foreach (var i in part.Items)
                {
                    var extra = new[] { i.Owner, i.Due }.Where(x => !string.IsNullOrWhiteSpace(x)).ToList();
                    sb.AppendLine($"- {i.Text}{(extra.Count > 0 ? $"（{string.Join("，", extra)}）" : "")}");
                }
                sb.AppendLine();
            }

            var todos = n.Parts().Where(p => p.Style == "todo").SelectMany(p => p.Items).Where(i => !string.IsNullOrWhiteSpace(i.Text)).ToList();
            if (todos.Count > 0)
            {
                sb.AppendLine("## 督办事项");
                sb.AppendLine();
                sb.AppendLine("| 序号 | 事项 | 责任人 | 完成时限 |");
                sb.AppendLine("|---|---|---|---|");
                for (var i = 0; i < todos.Count; i++)
                    sb.AppendLine($"| {i + 1} | {todos[i].Text} | {todos[i].Owner ?? "—"} | {todos[i].Due ?? "—"} |");
                sb.AppendLine();
            }
        }

        if (!string.IsNullOrWhiteSpace(meta.Recorder) || !string.IsNullOrWhiteSpace(meta.RecordDate))
        {
            sb.AppendLine("---");
            sb.AppendLine();
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(meta.Recorder)) parts.Add($"记录人：{meta.Recorder}");
            if (!string.IsNullOrWhiteSpace(meta.RecordDate)) parts.Add($"记录时间：{meta.RecordDate}");
            sb.AppendLine(string.Join("　　", parts));
        }
        return sb.ToString();
    }

    /// AI-summarized formal meeting minutes only (clean plain text without Markdown punctuation).
    public static string NotesOnlyPlainText(Session s, FormalMinutesMeta? meta = null)
    {
        meta ??= FormalMinutesMeta.FromSession(s);
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("会议纪要");
        sb.AppendLine(new string('=', 36));
        sb.AppendLine($"会议名称：{meta.MeetingName}");
        sb.AppendLine($"会议时间：{meta.MeetingTime}");
        if (!string.IsNullOrWhiteSpace(meta.Location)) sb.AppendLine($"会议地点：{meta.Location}");
        if (!string.IsNullOrWhiteSpace(meta.Attendees)) sb.AppendLine($"参会人员：{meta.Attendees.Replace("\r\n", "、").Replace('\n', '、')}");
        if (!string.IsNullOrWhiteSpace(meta.Host)) sb.AppendLine($"会议主持人：{meta.Host}");
        sb.AppendLine();

        if (s.Notes is { IsEmpty: false } written)
        {
            var n = SpeakerLabels.WithNames(written, SpeakerLabels.Names(s));
            sb.AppendLine("【会议议程】");
            if (n.Topics.Count > 0)
            {
                for (var i = 0; i < n.Topics.Count; i++)
                    sb.AppendLine($"{i + 1}、{n.Topics[i].Title}");
            }
            else if (!string.IsNullOrWhiteSpace(n.Summary))
            {
                sb.AppendLine($"1、{n.Summary}");
            }
            sb.AppendLine();

            sb.AppendLine("【会议纪要】");
            if (!string.IsNullOrWhiteSpace(n.Summary))
            {
                sb.AppendLine(n.Summary);
                sb.AppendLine();
            }
            var idx = 0;
            foreach (var t in n.Topics)
            {
                idx++;
                sb.AppendLine($"{WordExport.ChineseSectionNum(idx)}、{t.Title}：");
                if (!string.IsNullOrWhiteSpace(t.Summary)) sb.AppendLine($"  {t.Summary}");
                for (var i = 0; i < t.Points.Count; i++)
                    sb.AppendLine($"  {i + 1}）{t.Points[i]}");
                if (t.Fishbone is { } f)
                {
                    sb.AppendLine($"  原因分析：{f.Question}");
                    foreach (var b in f.Branches) sb.AppendLine($"    - {b.Label}：{b.Detail}");
                }
                sb.AppendLine();
            }
            foreach (var part in n.Parts().Where(p => p.Style != "todo" && p.Items.Count > 0))
            {
                idx++;
                sb.AppendLine($"{WordExport.ChineseSectionNum(idx)}、{part.Title}：");
                for (var i = 0; i < part.Items.Count; i++)
                {
                    var item = part.Items[i];
                    var extra = new[] { item.Owner, item.Due }.Where(x => !string.IsNullOrWhiteSpace(x)).ToList();
                    sb.AppendLine($"  {i + 1}）{item.Text}{(extra.Count > 0 ? $"（{string.Join("，", extra)}）" : "")}");
                }
                sb.AppendLine();
            }

            var todos = n.Parts().Where(p => p.Style == "todo").SelectMany(p => p.Items).Where(i => !string.IsNullOrWhiteSpace(i.Text)).ToList();
            if (todos.Count > 0)
            {
                sb.AppendLine("【督办事项】");
                for (var i = 0; i < todos.Count; i++)
                {
                    var item = todos[i];
                    var tags = new List<string>();
                    if (!string.IsNullOrWhiteSpace(item.Owner)) tags.Add($"责任人：{item.Owner.Trim()}");
                    if (!string.IsNullOrWhiteSpace(item.Due)) tags.Add($"完成时限：{item.Due.Trim()}");
                    sb.AppendLine($"{i + 1}、{item.Text.Trim()}{(tags.Count > 0 ? $"（{string.Join("；", tags)}）" : "")}");
                }
                sb.AppendLine();
            }
        }

        if (!string.IsNullOrWhiteSpace(meta.Recorder) || !string.IsNullOrWhiteSpace(meta.RecordDate))
        {
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(meta.Recorder)) parts.Add($"记录人：{meta.Recorder}");
            if (!string.IsNullOrWhiteSpace(meta.RecordDate)) parts.Add($"记录时间：{meta.RecordDate}");
            sb.AppendLine(string.Join("　　", parts));
        }
        return sb.ToString();
    }

    /// Clean plain text export with both AI notes and full timestamped transcript (no Markdown markers).
    public static string PlainText(Session s, bool includeTranslation = true)
    {
        var sb = new System.Text.StringBuilder();
        var start = s.StartedAt.ToLocalTime();
        string At(double seconds) => NotesPrompt.ClockAt(start, seconds);
        var end = s.EndedAt?.ToLocalTime();
        sb.AppendLine(s.DisplayTitle);
        sb.AppendLine($"{NotesPrompt.When(start)}{(end != null ? $" - {end:HH:mm}" : "")} | 时长 {Clock(s.Duration.TotalSeconds)}");
        sb.AppendLine(new string('=', 36));
        sb.AppendLine();

        if (s.Notes is { IsEmpty: false } written)
        {
            var n = SpeakerLabels.WithNames(written, SpeakerLabels.Names(s));
            sb.AppendLine("【纪要】");
            if (n.Summary.Length > 0)
            {
                sb.AppendLine(n.Summary);
                sb.AppendLine();
            }
            if (n.Topics.Count > 0)
            {
                var idx = 0;
                foreach (var t in n.Topics)
                {
                    idx++;
                    sb.AppendLine($"{WordExport.ChineseSectionNum(idx)}、{t.Title}（{At(t.Start)}）");
                    if (!string.IsNullOrWhiteSpace(t.Summary)) sb.AppendLine($"  {t.Summary}");
                    for (var i = 0; i < t.Points.Count; i++)
                        sb.AppendLine($"  {i + 1}）{t.Points[i]}{(t.PointTime(i) is { } pt ? $"（{At(pt)}）" : "")}");
                    if (t.Fishbone is { } f)
                    {
                        sb.AppendLine($"  原因分析：{f.Question}");
                        foreach (var b in f.Branches) sb.AppendLine($"    - {b.Label}：{b.Detail}");
                    }
                    sb.AppendLine();
                }
            }
            foreach (var part in n.Parts().Where(p => p.Items.Count > 0))
            {
                sb.AppendLine($"【{part.Title}】");
                for (var i = 0; i < part.Items.Count; i++)
                {
                    var item = part.Items[i];
                    var extra = new[] { item.Owner, item.Due }.Where(x => !string.IsNullOrWhiteSpace(x)).ToList();
                    sb.AppendLine($"{i + 1}、{item.Text}{(extra.Count > 0 ? $"（{string.Join("，", extra)}）" : "")}");
                }
                sb.AppendLine();
            }
            if (n.Terms.Count > 0)
            {
                sb.AppendLine("【人名与术语】");
                foreach (var t in NoteTerm.Ordered(n.Terms))
                    sb.AppendLine($"- {t.Name}：{t.Note}{(t.Heard.Count > 0 ? $"（识别成 {string.Join("、", t.Heard)}）" : "")}");
                sb.AppendLine();
            }
        }

        sb.AppendLine("【逐字稿】");
        var numbers = SpeakerLabels.Numbers(s.Lines);
        var names = SpeakerLabels.Names(s);
        foreach (var l in s.Lines)
        {
            var who = SpeakerLabels.Who(l, numbers, names);
            sb.AppendLine($"[{At(l.T)}] {who}：{l.Src}");
            if (includeTranslation && !string.IsNullOrEmpty(l.Dst)) sb.AppendLine($"  {l.Dst}");
        }
        return sb.ToString();
    }
}
