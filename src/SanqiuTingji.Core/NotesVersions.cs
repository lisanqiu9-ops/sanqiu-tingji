using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SanqiuTingji;

/// Stable source identifiers stored in <c>notes-versions.json</c>.
public static class NoteVersionSource
{
    public const string Cloud = "cloud";
    public const string Cli = "cli";
    public const string Workshop = "workshop";
    public const string Legacy = "legacy";
}

/// Metadata recorded alongside each saved meeting notes version.
public sealed record NoteVersionMeta(
    string SourceKind,
    string EngineLabel,
    string? TemplateId,
    string? TemplateName,
    string Language = "Simplified Chinese",
    long? DurationMs = null,
    string? PromptAngle = null);

/// One archived final version of a meeting's structured notes.
public sealed class NoteVersion
{
    public string Id { get; set; } = "";
    /// Monotonically increasing display number (v1, v2, v3…); deleting a version never renumbers others.
    public int Seq { get; set; }
    /// Optional user-defined label (e.g. "发群同步版"). Empty/null falls back to template name.
    public string? Label { get; set; }
    public DateTime CreatedAt { get; set; }
    public string SourceKind { get; set; } = NoteVersionSource.Legacy;
    public string EngineLabel { get; set; } = "";
    public string? TemplateId { get; set; }
    /// Snapshot of the template name at generation time so renaming/deleting custom templates keeps history legible.
    public string TemplateName { get; set; } = "";
    public string Language { get; set; } = "Simplified Chinese";
    /// Reserved for optional per-run focus angle instructions.
    public string? PromptAngle { get; set; }
    public int CoveredLines { get; set; }
    /// Number of user notes included when this version was generated (absent when 0).
    public int? UserNoteCount { get; set; }
    /// Text-only digest kept for old builds and comparison with older archives.
    public string? TranscriptHash { get; set; }
    public string? SourceSessionId { get; set; }
    public string? SourceFingerprint { get; set; }
    /// Position i corresponds to N(i+1), not to the i-th non-empty or timestamp-sorted note.
    /// Null slots were omitted from the prompt or did not have an unambiguous stable id.
    public List<string?>? UserNoteIds { get; set; }
    public long? DurationMs { get; set; }
    public MeetingNotes Notes { get; set; } = new();

    public string ShortTemplateName()
    {
        var raw = string.IsNullOrWhiteSpace(TemplateName) ? "会议纪要" : TemplateName.Trim();
        var cut = raw.IndexOfAny(['（', '(']);
        if (cut > 0)
        {
            var head = raw[..cut].Trim();
            if (head.Length > 0) return head;
        }
        return raw;
    }

    public string ShortEngineLabel()
    {
        var raw = EngineLabel?.Trim() ?? "";
        if (raw.Length == 0)
            return SourceKind switch
            {
                NoteVersionSource.Cloud => "云端 API",
                NoteVersionSource.Cli => "本地 CLI",
                NoteVersionSource.Workshop => "手工工坊",
                _ => "历史版本",
            };
        if (SourceKind == NoteVersionSource.Workshop) return "手工工坊";
        if (SourceKind == NoteVersionSource.Legacy) return "历史版本";

        // "Antigravity (agy)" or "Antigravity (agy) · model" -> "agy"
        var open = raw.IndexOf('(');
        var close = open >= 0 ? raw.IndexOf(')', open + 1) : -1;
        if (open >= 0 && close > open + 1 && close - open - 1 <= 16)
            return raw[(open + 1)..close].Trim();

        // "DeepSeek · deepseek-v4-pro" -> "DeepSeek"
        var sep = raw.IndexOf('·');
        if (sep > 0)
        {
            var head = raw[..sep].Trim();
            if (head.Length > 0) return head;
        }
        return raw.Length <= 14 ? raw : raw[..14];
    }

    public string DisplayTitle(bool shortName = true)
    {
        if (!string.IsNullOrWhiteSpace(Label)) return $"v{Seq} · {Label.Trim()}";
        var name = shortName ? ShortTemplateName() : (string.IsNullOrWhiteSpace(TemplateName) ? "会议纪要" : TemplateName.Trim());
        return $"v{Seq} · {name}";
    }

    public string FormatDuration()
    {
        if (SourceKind == NoteVersionSource.Workshop) return "手动回填";
        if (DurationMs is not { } ms || ms <= 0) return "";
        var secs = Math.Max(1, (int)Math.Round(ms / 1000.0));
        if (secs < 60) return $"{secs}s";
        var mins = secs / 60;
        var rem = secs % 60;
        return rem == 0 ? $"{mins}m" : $"{mins}m {rem}s";
    }

    public int ApproxWordCount()
    {
        static int CountText(string? text)
        {
            if (string.IsNullOrEmpty(text)) return 0;
            var n = 0;
            foreach (var ch in text)
                if (!char.IsWhiteSpace(ch)) n++;
            return n;
        }

        var total = CountText(Notes.Summary);
        foreach (var t in Notes.Topics)
        {
            total += CountText(t.Title) + CountText(t.Summary);
            foreach (var p in t.Points) total += CountText(p);
            if (t.Fishbone is { } fb)
            {
                total += CountText(fb.Question);
                foreach (var b in fb.Branches) total += CountText(b.Label) + CountText(b.Detail);
            }
        }
        foreach (var part in Notes.Parts())
        {
            foreach (var item in part.Items)
                total += CountText(item.Text) + CountText(item.Owner) + CountText(item.Due);
        }
        foreach (var term in Notes.Terms)
            total += CountText(term.Name) + CountText(term.Note);
        return total;
    }

    public bool IsTranscriptStale(string currentTranscriptHash) =>
        !string.IsNullOrEmpty(TranscriptHash) && TranscriptHash != currentTranscriptHash;

    public bool IsTranscriptStale(Session session) => IsTranscriptStale(new NoteSourceCheck(session));
    public bool IsTranscriptStale(NoteSourceCheck check) => GetSourceStatus(check) == NoteSourceStatus.Stale;
    public NoteSourceStatus GetSourceStatus(Session session) => GetSourceStatus(new NoteSourceCheck(session));

    public NoteSourceStatus GetSourceStatus(NoteSourceCheck check)
    {
        if (HasSourceMetadata)
        {
            if (!BoundTo(check)) return NoteSourceStatus.Unknown;
            return SourceFingerprint == check.Fingerprint ? NoteSourceStatus.Current : NoteSourceStatus.Stale;
        }
        // Old builds hashed at commit time. A difference is useful, but matching text
        // and counts cannot prove which N# an in-flight request originally received.
        return !string.IsNullOrEmpty(TranscriptHash) && TranscriptHash != check.LegacyHash
            ? NoteSourceStatus.Stale : NoteSourceStatus.Unknown;
    }

    /// A changed meeting can still contain the original note, at a different position.
    /// Never fall back from a missing, ambiguous or skipped id to another note at N#.
    public UserNote? ResolveUserNote(Session session, int number) => ResolveUserNote(new NoteSourceCheck(session), number);
    public UserNote? ResolveUserNote(NoteSourceCheck check, int number)
    {
        if (!BoundTo(check) || UserNoteIds == null || number < 1 || number > UserNoteIds.Count) return null;
        var id = UserNoteIds[number - 1];
        if (string.IsNullOrWhiteSpace(id) || UserNoteIds.IndexOf(id) != UserNoteIds.LastIndexOf(id)) return null;
        return check.Find(id);
    }

    private bool HasSourceMetadata => SourceSessionId != null || SourceFingerprint != null || UserNoteIds != null;
    private bool BoundTo(NoteSourceCheck check) => SourceSessionId == check.SessionId && SourceFingerprint is { Length: 64 };

    internal NoteVersion Clone() =>
        JsonSerializer.Deserialize<NoteVersion>(JsonSerializer.Serialize(this, Json.Options), Json.Options)!;
}

/// On-disk sidecar file stored per session at <c>&lt;sessionDir&gt;/notes-versions.json</c>.
public sealed class NotesVersionArchive
{
    public const int CurrentSchemaVersion = 1;
    public const int SoftWarningLimit = 20;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;
    public int NextSeq { get; set; } = 1;
    public string? ActiveVersionId { get; set; }
    public List<NoteVersion> Versions { get; set; } = [];
}

/// Snapshot view returned to the UI for a single meeting's notes versions.
public sealed record NotesVersionState(
    IReadOnlyList<NoteVersion> Versions,
    string? ActiveVersionId,
    bool IsImplicitLegacy)
{
    public static readonly NotesVersionState Empty = new([], null, false);

    public NoteVersion? Active =>
        Versions.FirstOrDefault(v => v.Id == ActiveVersionId) ?? Versions.FirstOrDefault();

    public NoteVersion? Find(string? id) =>
        string.IsNullOrEmpty(id) ? null : Versions.FirstOrDefault(v => v.Id == id);
}

public sealed partial class SessionStore
{
    public const string NotesVersionsFileName = "notes-versions.json";
    private const string ImplicitLegacyVersionId = "legacy";
    private readonly Dictionary<string, NotesVersionArchive?> versionCache = new(StringComparer.Ordinal);

    public string NotesVersionsPath(string sessionId) => Path.Combine(Folder(sessionId), NotesVersionsFileName);

    /// Short deterministic fingerprint of transcript text (stores no transcript content).
    public static string ComputeTranscriptHash(IReadOnlyList<TranscriptLine> lines)
    {
        if (lines.Count == 0) return "";
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var header = Encoding.UTF8.GetBytes($"n={lines.Count}\n");
        sha.AppendData(header);
        for (var i = 0; i < lines.Count; i++)
        {
            var src = lines[i].Src ?? "";
            var bytes = Encoding.UTF8.GetBytes(src);
            sha.AppendData(bytes);
            sha.AppendData([(byte)'\n']);
        }
        return Convert.ToHexString(sha.GetHashAndReset())[..16].ToLowerInvariant();
    }

    /// Deterministic fingerprint covering both transcript lines and user notes.
    /// Identical to <see cref="ComputeTranscriptHash"/> when there are no user notes so existing versions stay valid.
    public static string ComputeSourceHash(IReadOnlyList<TranscriptLine> lines, IReadOnlyList<UserNote>? userNotes)
    {
        if (userNotes == null || userNotes.Count == 0) return ComputeTranscriptHash(lines);
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        sha.AppendData(Encoding.UTF8.GetBytes($"n={lines.Count};u={userNotes.Count}\n"));
        for (var i = 0; i < lines.Count; i++)
        {
            sha.AppendData(Encoding.UTF8.GetBytes(lines[i].Src ?? ""));
            sha.AppendData([(byte)'\n']);
        }
        sha.AppendData(Encoding.UTF8.GetBytes("---USER-NOTES---\n"));
        for (var i = 0; i < userNotes.Count; i++)
        {
            var n = userNotes[i];
            var ts = n.T is { } sec ? sec.ToString("F2", System.Globalization.CultureInfo.InvariantCulture) : "";
            sha.AppendData(Encoding.UTF8.GetBytes($"{ts}|{n.Text}\n"));
        }
        return Convert.ToHexString(sha.GetHashAndReset())[..16].ToLowerInvariant();
    }

    private void ClearVersionCache(string sessionId) => versionCache.Remove(sessionId);

    /// Lazy-loads a meeting's version list without writing to disk for legacy single-note sessions.
    public NotesVersionState GetNotesVersions(string sessionId, IReadOnlyList<NoteTemplate>? customTemplates = null)
    {
        Session? snap;
        NotesVersionArchive? archive;
        lock (saveWriter)
        {
            // Read both sides of an adopt/commit together. Mixing two revisions would
            // temporarily present a spurious external version with no evidence map.
            lock (gate) snap = SnapshotLocked(sessionId);
            if (snap == null) return NotesVersionState.Empty;
            archive = LoadArchiveLocked(sessionId);
        }

        if (archive == null || archive.Versions.Count == 0)
        {
            if (snap.Notes is not { IsEmpty: false } legacy) return NotesVersionState.Empty;
            var implicitVersion = BuildLegacyVersion(snap, legacy, seq: 1, id: ImplicitLegacyVersionId, customTemplates);
            return new NotesVersionState([implicitVersion], implicitVersion.Id, IsImplicitLegacy: true);
        }

        var list = archive.Versions.Select(v => v.Clone()).ToList();
        var activeId = ResolveActiveId(list, archive.ActiveVersionId);

        // If session.json was changed externally / by an older version, expose it as a trailing read-only snapshot.
        if (snap.Notes is { IsEmpty: false } currentNotes)
        {
            var activeVer = list.FirstOrDefault(v => v.Id == activeId);
            if (activeVer == null || !NotesEqual(activeVer.Notes, currentNotes))
            {
                var nextSeq = Math.Max(archive.NextSeq, list.Max(v => v.Seq) + 1);
                var external = BuildLegacyVersion(snap, currentNotes, nextSeq, ImplicitLegacyVersionId, customTemplates);
                list.Add(external);
                activeId = external.Id;
            }
        }

        return new NotesVersionState(list, activeId, IsImplicitLegacy: false);
    }

    /// Appends a newly generated final notes version atomically.
    /// When <paramref name="keepExistingActive"/> is true (1A flow) and the meeting already has a formal note,
    /// the existing active version stays untouched in <c>session.json</c> while the new version is stored in
    /// <c>notes-versions.json</c> for preview and comparison. First-ever notes (0 -> 1) are always adopted.
    public bool TryCommitNotesVersion(
        string sessionId,
        MeetingNotes notes,
        NoteVersionMeta meta,
        bool keepExistingActive,
        CancellationToken ct,
        out NoteVersion? committed,
        out bool adopted,
        IReadOnlyList<NoteTemplate>? customTemplates = null) =>
        // Preserve this legacy API's change detector, but a caller-supplied engine
        // label is never evidence of which notes were in a particular prompt.
        TryCommitNotesVersion(sessionId, notes, meta, keepExistingActive, ct, out committed, out adopted,
            customTemplates, source: null, legacyDigest: meta.SourceKind is NoteVersionSource.Cloud or NoteVersionSource.Cli);

    internal bool TryCommitNotesVersion(
        string sessionId,
        MeetingNotes notes,
        NoteVersionMeta meta,
        bool keepExistingActive,
        CancellationToken ct,
        out NoteVersion? committed,
        out bool adopted,
        IReadOnlyList<NoteTemplate>? customTemplates,
        NoteGenerationSource? source,
        bool legacyDigest = false)
    {
        committed = null;
        adopted = false;
        lock (saveWriter)
        {
            ct.ThrowIfCancellationRequested();
            Session? snap;
            bool isLive;
            lock (gate)
            {
                snap = SnapshotLocked(sessionId, deep: true);
                isLive = LiveId == sessionId;
            }
            if (snap == null || source != null && source.SessionId != sessionId) return false;

            var existingArchive = LoadArchiveLocked(sessionId);
            var previousRaw = ReadRawArchiveLocked(sessionId);
            if (File.Exists(NotesVersionsPath(sessionId)) && (previousRaw == null || existingArchive == null)) return false;
            var working = existingArchive == null
                ? new NotesVersionArchive()
                : CloneArchive(existingArchive);

            // End() clears LiveId before automatic generation. An in-process draft is
            // still provisional; unlike an old file that simply lacks the Final flag.
            var hasFormalCurrent = snap.Notes is { IsEmpty: false, IsLiveDraft: false } && !(isLive && !snap.Notes.Final);
            var hadAnyVersion = working.Versions.Count > 0 || hasFormalCurrent;

            if (working.Versions.Count == 0 && hasFormalCurrent && snap.Notes != null)
            {
                // Lazy-migrate the single existing note into v1 before appending v2.
                var v1 = BuildLegacyVersion(snap, snap.Notes, seq: 1, id: NewVersionId(), customTemplates);
                working.Versions.Add(v1);
                working.ActiveVersionId = v1.Id;
                working.NextSeq = 2;
            }
            else if (working.Versions.Count > 0 && hasFormalCurrent && snap.Notes != null)
            {
                // Preserve out-of-band session.json edits before appending a new version.
                var curActiveId = ResolveActiveId(working.Versions, working.ActiveVersionId);
                working.ActiveVersionId = curActiveId;
                var curActive = working.Versions.FirstOrDefault(v => v.Id == curActiveId);
                if (curActive == null || !NotesEqual(curActive.Notes, snap.Notes))
                {
                    var extSeq = Math.Max(working.NextSeq, working.Versions.Max(v => v.Seq) + 1);
                    var ext = BuildLegacyVersion(snap, snap.Notes, extSeq, NewVersionId(), customTemplates);
                    working.Versions.Add(ext);
                    working.ActiveVersionId = ext.Id;
                    working.NextSeq = extSeq + 1;
                }
            }

            var nextSeq = working.Versions.Count == 0
                ? Math.Max(1, working.NextSeq)
                : Math.Max(working.NextSeq, working.Versions.Max(v => v.Seq) + 1);

            var tplId = meta.TemplateId ?? notes.TemplateId ?? snap.TemplateId;
            var tplName = ResolveTemplateName(meta.TemplateName, tplId, customTemplates);
            var newVersion = new NoteVersion
            {
                Id = NewVersionId(),
                Seq = nextSeq,
                CreatedAt = (notes.UpdatedAt ?? DateTime.UtcNow).ToUniversalTime(),
                SourceKind = string.IsNullOrWhiteSpace(meta.SourceKind) ? NoteVersionSource.Cloud : meta.SourceKind,
                EngineLabel = meta.EngineLabel?.Trim() ?? "",
                TemplateId = tplId,
                TemplateName = tplName,
                Language = string.IsNullOrWhiteSpace(meta.Language) ? "Simplified Chinese" : meta.Language,
                PromptAngle = string.IsNullOrWhiteSpace(meta.PromptAngle) ? null : meta.PromptAngle.Trim(),
                CoveredLines = source?.LineTimes.Length ?? (legacyDigest && notes.Covered == 0 ? snap.Lines.Count : notes.Covered),
                UserNoteCount = legacyDigest && snap.UserNotes is { Count: > 0 } all ? all.Count : source?.Count,
                TranscriptHash = legacyDigest ? ComputeSourceHash(snap.Lines, snap.UserNotes) : source?.LegacyHash,
                SourceFingerprint = source?.Fingerprint,
                SourceSessionId = source?.SessionId,
                UserNoteIds = source?.Map(),
                DurationMs = meta.DurationMs is > 0 ? meta.DurationMs : null,
                Notes = CloneNotes(notes),
            };
            working.Versions.Add(newVersion);
            working.NextSeq = nextSeq + 1;

            var shouldAdopt = !hadAnyVersion || !keepExistingActive;
            if (shouldAdopt)
                working.ActiveVersionId = newVersion.Id;
            else
                working.ActiveVersionId = ResolveActiveId(working.Versions, working.ActiveVersionId);

            var sessionFile = Path.Combine(Folder(sessionId), "session.json");
            var sessionPending = sessionFile + ".notes.tmp";
            var archiveWritten = false;
            try
            {
                ct.ThrowIfCancellationRequested();
                if (!WriteArchiveAtomicLocked(sessionId, working, ct)) return false;
                archiveWritten = true;

                if (shouldAdopt)
                {
                    snap.Notes = CloneNotes(notes);
                    File.WriteAllText(sessionPending, JsonSerializer.Serialize(snap, Json.Options));
                    lock (gate)
                    {
                        ct.ThrowIfCancellationRequested();
                        var current = sessions.FirstOrDefault(s => s.Id == sessionId);
                        if (current == null)
                        {
                            RestoreArchiveLocked(sessionId, previousRaw, existingArchive);
                            return false;
                        }
                        File.Move(sessionPending, sessionFile, true);
                        current.Notes = notes;
                    }
                }
                else
                {
                    lock (gate)
                    {
                        if (!sessions.Any(s => s.Id == sessionId))
                        {
                            RestoreArchiveLocked(sessionId, previousRaw, existingArchive);
                            return false;
                        }
                    }
                }

                versionCache[sessionId] = working;
                committed = newVersion.Clone();
                adopted = shouldAdopt;
            }
            catch (OperationCanceledException)
            {
                if (archiveWritten) RestoreArchiveLocked(sessionId, previousRaw, existingArchive);
                throw;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (archiveWritten) RestoreArchiveLocked(sessionId, previousRaw, existingArchive);
                Log.Debug($"store: notes version commit failed {e.GetType().Name}");
                return false;
            }
            finally
            {
                TryDeleteQuietly(sessionPending);
            }
        }
        Changed?.Invoke();
        return true;
    }

    /// Promotes an archived version to be the active version projected into <c>session.Notes</c>.
    public bool TryAdoptNotesVersion(
        string sessionId,
        string versionId,
        bool syncTemplate = true,
        IReadOnlyList<NoteTemplate>? knownTemplates = null,
        string? defaultTemplateId = null)
    {
        lock (saveWriter)
        {
            var snap = SnapshotForGeneration(sessionId);
            if (snap == null) return false;

            var existingArchive = LoadArchiveLocked(sessionId);
            var previousRaw = ReadRawArchiveLocked(sessionId);
            if (File.Exists(NotesVersionsPath(sessionId)) && (previousRaw == null || existingArchive == null)) return false;
            var working = MaterializeWorkingArchiveLocked(sessionId, snap, existingArchive, knownTemplates);
            if (working == null) return false;

            var target = working.Versions.FirstOrDefault(v => v.Id == versionId);
            if (target == null && versionId == ImplicitLegacyVersionId)
                target = working.Versions.FirstOrDefault(v => v.Id == working.ActiveVersionId);
            if (target == null) return false;

            working.ActiveVersionId = target.Id;
            var adoptedNotes = CloneNotes(target.Notes);
            string? nextTemplateId = snap.TemplateId;
            var shouldSyncTemplate = false;
            if (syncTemplate && !string.IsNullOrWhiteSpace(target.TemplateId))
            {
                var exists = knownTemplates != null
                    ? knownTemplates.Any(t => t.Id == target.TemplateId)
                    : NoteTemplates.BuiltIn.Any(t => t.Id == target.TemplateId);
                if (exists)
                {
                    shouldSyncTemplate = true;
                    nextTemplateId = defaultTemplateId != null && target.TemplateId == defaultTemplateId
                        ? null
                        : target.TemplateId;
                }
            }

            var sessionFile = Path.Combine(Folder(sessionId), "session.json");
            var sessionPending = sessionFile + ".notes.tmp";
            var archiveWritten = false;
            try
            {
                if (!WriteArchiveAtomicLocked(sessionId, working, CancellationToken.None)) return false;
                archiveWritten = true;

                snap.Notes = adoptedNotes;
                if (shouldSyncTemplate) snap.TemplateId = nextTemplateId;
                File.WriteAllText(sessionPending, JsonSerializer.Serialize(snap, Json.Options));
                lock (gate)
                {
                    var current = sessions.FirstOrDefault(s => s.Id == sessionId);
                    if (current == null)
                    {
                        RestoreArchiveLocked(sessionId, previousRaw, existingArchive);
                        return false;
                    }
                    File.Move(sessionPending, sessionFile, true);
                    current.Notes = CloneNotes(adoptedNotes);
                    if (shouldSyncTemplate) current.TemplateId = nextTemplateId;
                }
                versionCache[sessionId] = working;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (archiveWritten) RestoreArchiveLocked(sessionId, previousRaw, existingArchive);
                Log.Debug($"store: notes version adopt failed {e.GetType().Name}");
                return false;
            }
            finally
            {
                TryDeleteQuietly(sessionPending);
            }
        }
        Changed?.Invoke();
        return true;
    }

    /// Sets or clears a user-defined display label on a notes version.
    public bool TryRenameNotesVersion(
        string sessionId,
        string versionId,
        string? label,
        IReadOnlyList<NoteTemplate>? customTemplates = null)
    {
        var normalized = string.IsNullOrWhiteSpace(label) ? null : label.Trim();
        if (normalized is { Length: > 40 }) normalized = normalized[..40];

        lock (saveWriter)
        {
            Session? snap;
            lock (gate) snap = SnapshotLocked(sessionId);
            if (snap == null) return false;

            var existingArchive = LoadArchiveLocked(sessionId);
            var working = MaterializeWorkingArchiveLocked(sessionId, snap, existingArchive, customTemplates);
            if (working == null) return false;

            NoteVersion? target = working.Versions.FirstOrDefault(v => v.Id == versionId);
            if (target == null && versionId == ImplicitLegacyVersionId)
                target = working.Versions.FirstOrDefault(v => v.Id == working.ActiveVersionId);
            if (target == null) return false;

            target.Label = normalized;
            if (!WriteArchiveAtomicLocked(sessionId, working, CancellationToken.None)) return false;
            versionCache[sessionId] = working;
        }
        Changed?.Invoke();
        return true;
    }

    /// Deletes a non-active notes version. Deleting the currently adopted version is blocked to prevent empty-note accidents.
    public bool TryDeleteNotesVersion(string sessionId, string versionId, out string? error)
    {
        error = null;
        lock (saveWriter)
        {
            Session? snap;
            lock (gate) snap = SnapshotLocked(sessionId);
            if (snap == null)
            {
                error = "未找到对应的会议记录。";
                return false;
            }

            var existingArchive = LoadArchiveLocked(sessionId);
            if (existingArchive == null || existingArchive.Versions.Count == 0)
            {
                error = "当前仅有一个采用版本，无法直接删除。";
                return false;
            }

            var working = CloneArchive(existingArchive);
            var activeId = ResolveActiveId(working.Versions, working.ActiveVersionId);
            if (versionId == activeId)
            {
                error = "请先将其他版本设为当前采用版，再删除此版本。";
                return false;
            }

            var removed = working.Versions.RemoveAll(v => v.Id == versionId);
            if (removed == 0)
            {
                error = "未找到要删除的纪要版本。";
                return false;
            }
            working.ActiveVersionId = activeId;
            if (!WriteArchiveAtomicLocked(sessionId, working, CancellationToken.None))
            {
                error = "删除未能写入磁盘，请检查权限后重试。";
                return false;
            }
            versionCache[sessionId] = working;
        }
        Changed?.Invoke();
        return true;
    }

    /// Keeps the active archived version in sync after in-place corrections (glossary replacement / term edit)
    /// or legacy <see cref="TryCommitNotes"/> writes, without altering other comparison versions.
    public void SyncActiveNotesVersion(string sessionId)
    {
        lock (saveWriter)
        {
            SyncActiveNotesVersionLocked(sessionId);
        }
    }

    private void SyncActiveNotesVersionLocked(string sessionId, bool preserveSource = true)
    {
        MeetingNotes? currentNotes;
        lock (gate)
        {
            var s = sessions.FirstOrDefault(x => x.Id == sessionId);
            if (s?.Notes == null) return;
            currentNotes = CloneNotes(s.Notes);
        }

        var existingArchive = LoadArchiveLocked(sessionId);
        if (existingArchive == null || existingArchive.Versions.Count == 0) return;

        var working = CloneArchive(existingArchive);
        var activeId = ResolveActiveId(working.Versions, working.ActiveVersionId);
        var active = working.Versions.FirstOrDefault(v => v.Id == activeId);
        if (active == null || preserveSource && NotesEqual(active.Notes, currentNotes)) return;

        if (!preserveSource)
        {
            // A whole replacement via TryCommitNotes is not an edit of the generated
            // version. Its N# references must never inherit the previous mapping.
            active.SourceFingerprint = active.SourceSessionId = active.TranscriptHash = null;
            active.UserNoteIds = null;
            active.UserNoteCount = null;
            active.CoveredLines = currentNotes.Covered;
        }
        active.Notes = currentNotes;
        if (WriteArchiveAtomicLocked(sessionId, working, CancellationToken.None))
            versionCache[sessionId] = working;
    }

    /// Detached from subsequent in-place edits. UI refreshes use the cheaper Snapshot instead.
    public Session? SnapshotForGeneration(string id)
    {
        lock (gate) return SnapshotLocked(id, deep: true);
    }

    private Session? SnapshotLocked(string id, bool deep = false)
    {
        var s = sessions.FirstOrDefault(x => x.Id == id);
        return s == null ? null : new Session
        {
            Id = s.Id, Title = s.Title, StartedAt = s.StartedAt, EndedAt = s.EndedAt, CreatedAt = s.CreatedAt,
            Lines = deep ? s.Lines.Select(line => line.Clone()).ToList() : s.Lines.ToList(),
            UserNotes = s.UserNotes is { Count: > 0 } un ? un.Select(n => n.Clone()).ToList() : null,
            RecordedSeconds = s.RecordedSeconds, HasAudio = s.HasAudio,
            Notes = deep && s.Notes != null ? CloneNotes(s.Notes) : s.Notes,
            Renamed = s.Renamed, TemplateId = s.TemplateId,
            VoiceNames = s.VoiceNames == null ? null : new(s.VoiceNames),
            VoiceGuesses = s.VoiceGuesses == null ? null : new(s.VoiceGuesses),
        };
    }

    private NotesVersionArchive? LoadArchiveLocked(string sessionId)
    {
        if (versionCache.TryGetValue(sessionId, out var cached)) return cached;
        var path = NotesVersionsPath(sessionId);
        if (!File.Exists(path))
        {
            versionCache[sessionId] = null;
            return null;
        }
        try
        {
            var parsed = JsonSerializer.Deserialize<NotesVersionArchive>(File.ReadAllText(path), Json.Options);
            if (parsed == null)
            {
                versionCache[sessionId] = null;
                return null;
            }
            parsed.Versions ??= [];
            parsed.Versions.RemoveAll(v => v == null || v.Notes == null || string.IsNullOrWhiteSpace(v.Id));
            parsed.Versions.Sort((a, b) => a.Seq.CompareTo(b.Seq));
            if (parsed.Versions.Count > 0)
                parsed.NextSeq = Math.Max(parsed.NextSeq, parsed.Versions.Max(v => v.Seq) + 1);
            else
                parsed.NextSeq = Math.Max(1, parsed.NextSeq);
            versionCache[sessionId] = parsed;
            return parsed;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            Log.Debug($"store: could not read notes-versions for {sessionId}: {e.GetType().Name}");
            return null;
        }
    }

    private NotesVersionArchive? MaterializeWorkingArchiveLocked(
        string sessionId, Session snap, NotesVersionArchive? existingArchive, IReadOnlyList<NoteTemplate>? customTemplates)
    {
        if (existingArchive == null || existingArchive.Versions.Count == 0)
        {
            if (snap.Notes is not { IsEmpty: false } legacy) return null;
            var v1 = BuildLegacyVersion(snap, legacy, seq: 1, id: NewVersionId(), customTemplates);
            return new NotesVersionArchive { NextSeq = 2, ActiveVersionId = v1.Id, Versions = [v1] };
        }
        var working = CloneArchive(existingArchive);
        if (snap.Notes is { IsEmpty: false } currentNotes)
        {
            var activeId = ResolveActiveId(working.Versions, working.ActiveVersionId);
            var active = working.Versions.FirstOrDefault(v => v.Id == activeId);
            if (active == null || !NotesEqual(active.Notes, currentNotes))
            {
                var nextSeq = Math.Max(working.NextSeq, working.Versions.Max(v => v.Seq) + 1);
                var ext = BuildLegacyVersion(snap, currentNotes, nextSeq, NewVersionId(), customTemplates);
                working.Versions.Add(ext);
                working.ActiveVersionId = ext.Id;
                working.NextSeq = nextSeq + 1;
            }
        }
        return working;
    }

    private bool WriteArchiveAtomicLocked(string sessionId, NotesVersionArchive archive, CancellationToken ct)
    {
        var dir = Folder(sessionId);
        Directory.CreateDirectory(dir);
        var path = NotesVersionsPath(sessionId);
        var pending = path + ".tmp";
        try
        {
            ct.ThrowIfCancellationRequested();
            File.WriteAllText(pending, JsonSerializer.Serialize(archive, Json.Options), new UTF8Encoding(false));
            ct.ThrowIfCancellationRequested();
            File.Move(pending, path, overwrite: true);
            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Debug($"store: write notes-versions failed {e.GetType().Name}");
            return false;
        }
        finally
        {
            TryDeleteQuietly(pending);
        }
    }

    private byte[]? ReadRawArchiveLocked(string sessionId)
    {
        var path = NotesVersionsPath(sessionId);
        if (!File.Exists(path)) return null;
        try { return File.ReadAllBytes(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    private void RestoreArchiveLocked(string sessionId, byte[]? previousRaw, NotesVersionArchive? previousArchive)
    {
        var path = NotesVersionsPath(sessionId);
        var pending = path + ".rollback.tmp";
        try
        {
            if (previousRaw == null)
            {
                if (File.Exists(path)) File.Delete(path);
            }
            else
            {
                File.WriteAllBytes(pending, previousRaw);
                File.Move(pending, path, overwrite: true);
            }
            versionCache[sessionId] = previousArchive;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            versionCache.Remove(sessionId);
            Log.Debug($"store: rollback notes-versions failed {e.GetType().Name}");
        }
        finally
        {
            TryDeleteQuietly(pending);
        }
    }

    private static NoteVersion BuildLegacyVersion(
        Session session, MeetingNotes notes, int seq, string id, IReadOnlyList<NoteTemplate>? customTemplates)
    {
        var tplId = notes.TemplateId ?? session.TemplateId;
        var tplName = ResolveTemplateName(null, tplId, customTemplates);
        var created = (notes.UpdatedAt ?? session.EndedAt ?? session.StartedAt).ToUniversalTime();
        return new NoteVersion
        {
            Id = id,
            Seq = seq,
            CreatedAt = created,
            SourceKind = NoteVersionSource.Legacy,
            EngineLabel = "历史版本",
            TemplateId = tplId,
            TemplateName = tplName,
            CoveredLines = notes.Covered > 0 ? notes.Covered : session.Lines.Count,
            // Legacy notes lack an original transcript fingerprint, so don't show false-positive stale warnings.
            TranscriptHash = null,
            Notes = CloneNotes(notes),
        };
    }

    private static string ResolveTemplateName(string? explicitName, string? templateId, IReadOnlyList<NoteTemplate>? customTemplates)
    {
        if (!string.IsNullOrWhiteSpace(explicitName)) return explicitName.Trim();
        if (!string.IsNullOrWhiteSpace(templateId))
        {
            var found = customTemplates?.FirstOrDefault(t => t.Id == templateId)
                        ?? NoteTemplates.BuiltIn.FirstOrDefault(t => t.Id == templateId);
            if (found != null) return found.Name;
        }
        return NoteTemplates.BuiltIn[0].Name;
    }

    private static string? ResolveActiveId(IReadOnlyList<NoteVersion> versions, string? preferredId)
    {
        if (versions.Count == 0) return null;
        if (!string.IsNullOrEmpty(preferredId) && versions.Any(v => v.Id == preferredId)) return preferredId;
        return versions[^1].Id;
    }

    private static string NewVersionId() => Guid.NewGuid().ToString("N")[..10];

    private static MeetingNotes CloneNotes(MeetingNotes notes)
    {
        var copy = JsonSerializer.Deserialize<MeetingNotes>(JsonSerializer.Serialize(notes, Json.Options), Json.Options)!;
        copy.IsLiveDraft = notes.IsLiveDraft;
        return copy;
    }

    private static NotesVersionArchive CloneArchive(NotesVersionArchive archive) =>
        JsonSerializer.Deserialize<NotesVersionArchive>(JsonSerializer.Serialize(archive, Json.Options), Json.Options)!;

    private static bool NotesEqual(MeetingNotes a, MeetingNotes b) =>
        string.Equals(JsonSerializer.Serialize(a, Json.Options), JsonSerializer.Serialize(b, Json.Options), StringComparison.Ordinal);

    private static void TryDeleteQuietly(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
