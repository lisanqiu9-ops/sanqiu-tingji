using SanqiuTingji.Localization;
using System.Windows;
using System.Windows.Threading;
using SanqiuTingji.Audio;
using SanqiuTingji.Speech;

namespace SanqiuTingji.App;

/// The product name shown to users. Kept in one place: it is not "Cicada"/"知了", which belong to
/// the macOS project this one follows.
public static class Brand
{
    public static string Name => "三秋听记";
    public static string Tagline => "本地会议转写与智能纪要";
}

/// Wires the engines together and owns the windows. Engines raise events on worker threads; every
/// handler here hops to the UI thread first.
public sealed class AppModel
{
    public AppSettings Settings { get; } = AppSettings.Load();
    public SessionStore Store { get; } = new();
    public AiClient Ai { get; } = new();
    public ModelStore Models { get; } = new();
    public TranslationService Translator { get; }
    public NotesEngine Notes { get; }
    public MeetingController? Meeting { get; private set; }
    public Recognizer? Recognizer { get; private set; }
    private readonly object voiceprintsGate = new();
    private Voiceprints? sharedVoiceprints;
    private bool voiceprintsFailed;
    private readonly IdleMemoryReclaimer idleReclaimer;

    /// Returns a lazily loaded shared CAM++ voiceprints engine (reused across live listening and offline imports).
    public Voiceprints? GetVoiceprints()
    {
        lock (voiceprintsGate)
        {
            if (sharedVoiceprints != null || voiceprintsFailed || !Models.Ready) return sharedVoiceprints;
            try { sharedVoiceprints = new Voiceprints(Models, eagerLoad: false); }
            catch (Exception e)
            {
                voiceprintsFailed = true;
                Log.Debug($"voiceprint model failed to load: {e.Message}");
            }
            return sharedVoiceprints;
        }
    }

    internal void MarkSpeechActivityActive() => idleReclaimer.MarkActive();
    internal void ScheduleIdleMemoryReclaim() => idleReclaimer.ScheduleIfIdle();

    /// True while listening, importing media, post-processing audio/speakers, or running AI notes/polish.
    public bool HasActiveTasks =>
        IsListening
        || Meeting?.IsPostProcessing == true
        || Imports.IsBusy
        || notesRuns.Count > 0
        || polishRuns.Count > 0
        || Notes.GeneratingId != null;

    /// Immediately releases native ONNX model handles when idle (used before migrating data directories).
    public void ReleaseNativeModelsNow()
    {
        idleReclaimer.MarkActive();
        var released = ReleaseIdleModels();
        if (released)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            IdleMemoryReclaimer.ReclaimProcessHeap();
        }
    }

    private bool IsSpeechEngineBusy() =>
        IsListening || Meeting?.IsPostProcessing == true || Imports.IsBusy;

    private bool ReleaseIdleModels()
    {
        var released = false;
        if (Recognizer?.TryUnload() == true) released = true;
        Voiceprints? vp;
        lock (voiceprintsGate) vp = sharedVoiceprints;
        if (vp?.TryUnload() == true) released = true;
        return released;
    }

    /// Applies the user's preferred SenseVoice language hint in the background without blocking UI.
    public void UpdateSpeechLanguage()
    {
        var lang = Settings.SpeechLanguage;
        if (Recognizer is not { } rec) return;
        _ = Task.Run(() =>
        {
            try { rec.SetLanguage(lang); }
            catch (Exception e) { Log.Debug($"recognizer: language switch failed {e.Message}"); }
        });
    }
    /// The user's own notes templates (built-in ones are in `NoteTemplates.BuiltIn`).
    public List<NoteTemplate> MyTemplates { get; } = NoteTemplates.LoadMine();
    /// The user's glossary: recognition is corrected against it, translations and notes follow it.
    public Glossary Glossary { get; } = new();
    /// Auto-learns recurring corrections from manual fixes & AI polish and ingests MCP proposals.
    public GlossaryLearning Learning { get; } = new();
    /// Background media import queue (non-blocking, multi-file, with async audio compression).
    public MediaImportQueue Imports { get; }
    /// Static read-only notice feed (supports Cloudflare primary domain + GitHub fallback).
    public NoticeService Notices { get; }
    private System.Threading.Timer? noticeTimer;

    public IReadOnlyList<NoteTemplate> Templates => NoteTemplates.All(MyTemplates);

    /// The template a meeting's notes follow: its own pick, else the default.
    public NoteTemplate TemplateFor(Session? s) => NoteTemplates.Find(s?.TemplateId ?? Settings.DefaultTemplateId, MyTemplates);

    public void SaveTemplates()
    {
        NoteTemplates.SaveMine(MyTemplates);
        // A deleted default falls back to the general template.
        if (Templates.All(t => t.Id != Settings.DefaultTemplateId))
        {
            Settings.DefaultTemplateId = NoteTemplates.DefaultId;
            Settings.Save();
        }
        StateChanged?.Invoke();
    }

    public event Action? StateChanged;
    public event Action<MeetingController.Subtitle>? Subtitle;
    public event Action<string>? LineChanged;
    public event Action? NotesChanged;
    public event Action? PolishChanged;
    public event Action<string>? Toast;
    public event Action<MeetingEndWatch.Pending?>? EndPending;

    private readonly Dispatcher ui = Application.Current.Dispatcher;
    private Task? loading;

    public bool IsListening => Meeting?.IsListening == true;
    public bool IsPaused => Meeting?.IsPaused == true;
    public double ElapsedSeconds => Meeting?.ElapsedSeconds ?? 0;
    public void SetPaused(bool paused) => Meeting?.SetPaused(paused);
    public string? LiveSessionId => Meeting?.SessionId;
    // Background processing can finish after a new meeting starts. Never share a global result across sessions.
    private readonly Dictionary<string, RecordingStatus> recordingStatus = [];
    public RecordingStatus RecordingFor(string id) => recordingStatus.GetValueOrDefault(id);

    private void OnRecordingStatus(string id, RecordingStatus status) => Ui(() =>
    {
        if (status is RecordingStatus.Saving or RecordingStatus.RetryPending or RecordingStatus.Failed)
            recordingStatus[id] = status;
        else recordingStatus.Remove(id);
        if (status == RecordingStatus.RetryPending) Say(L.T("原声暂未保存。请检查空间和权限，重启听记后会自动重试。"));
        if (status == RecordingStatus.Failed) Say(L.T("原声录制异常，录音可能缺失或不完整。请检查磁盘空间或写入权限。"));
        StateChanged?.Invoke();
    });
    // Unsubmitted and rejected edits live only in this process, outside AI/export snapshots.
    internal sealed record MemoDraft(string Text, double? Time, bool Attempted);
    private readonly Dictionary<(string Session, string Slot), MemoDraft> memoDrafts = [];
    internal const string QuickDraft = "quick", MainDraft = "main";
    internal bool HasRejectedMemos => memoDrafts.Count != 0;
    internal bool HasRejectedMemo(string id) => memoDrafts.Keys.Any(k => k.Session == id);
    internal MemoDraft? RejectedMemo(string id, string slot) => memoDrafts.GetValueOrDefault((id, slot));

    internal void TrackMemoDraft(string id, string slot, string? text)
    {
        var previous = RejectedMemo(id, slot);
        if (previous?.Text == text) return;
        var attempted = previous?.Attempted == true;
        double? at = attempted ? previous!.Time : IsListening && LiveSessionId == id ? ElapsedSeconds : previous?.Time;
        SetRejectedMemo(id, slot, string.IsNullOrWhiteSpace(text) ? null : text, at, attempted);
    }

    internal void SetRejectedMemo(string id, string slot, string? text, double? time = null, bool attempted = true)
    {
        var hadDraft = HasRejectedMemo(id);
        if (text == null) memoDrafts.Remove((id, slot));
        else memoDrafts[(id, slot)] = new(text, time, attempted);
        var hasDraft = HasRejectedMemo(id);
        if (hasDraft == hadDraft) return;
        Store.RetainForRetry(id, hasDraft);
        if (!IsListening) ui.BeginInvoke(() => StateChanged?.Invoke());
    }

    internal void ForgetDeletedAudio(string id) => recordingStatus.Remove(id);

    internal void ForgetDeletedMeeting(string id)
    {
        ForgetDeletedAudio(id);
        CancelPolish(id);
        reviews.Remove(id);
        foreach (var key in memoDrafts.Keys.Where(k => k.Session == id).ToArray()) memoDrafts.Remove(key);
    }

    public bool CliBridgeReady => CliBridge.FromSettings(Settings).IsReady;
    public bool ActiveCliReady => Settings.AiMode == AiEngineMode.LocalCli && CliBridgeReady;
    public bool ActiveCloudReady => Settings.AiMode == AiEngineMode.CloudApi && Ai.HasKey;

    // The dispatcher owns these requests; queued imports keep their own identity and token.
    public sealed class NotesRun(AiEngineMode mode, CancellationToken external) : IDisposable
    {
        internal CancellationTokenSource Source { get; } = CancellationTokenSource.CreateLinkedTokenSource(external);
        public DateTime StartedAt { get; } = DateTime.UtcNow;
        public bool IsCancelling => Source.IsCancellationRequested;
        internal Task CancellationCallbacks { get; private set; } = Task.CompletedTask;
        internal void Cancel() => CancellationCallbacks = Source.CancelAsync();
        internal string Progress { get; set; } = "纪要任务已提交";
        public string Status => IsCancelling
            ? L.T(mode == AiEngineMode.CloudApi ? "正在取消云端 API 任务…" : "正在取消本地 CLI 任务…") : L.T(Progress);
        public void Dispose() => Source.Dispose();
    }
    private readonly Dictionary<string, NotesRun> notesRuns = [];
    private readonly SemaphoreSlim notesSlot = new(1, 1);
    public NotesRun? NotesRunFor(string id) => notesRuns.GetValueOrDefault(id);

    public void CancelNotes(string id)
    {
        ui.VerifyAccess();
        if (NotesRunFor(id) is not { IsCancelling: false } run) return;
        run.Cancel();
        NotesChanged?.Invoke();
    }

    public sealed class PolishRun(AiEngineMode mode, CancellationToken external) : IDisposable
    {
        internal CancellationTokenSource Source { get; } = CancellationTokenSource.CreateLinkedTokenSource(external);
        public bool IsCancelling => Source.IsCancellationRequested;
        internal void Cancel() => _ = Source.CancelAsync();
        internal string Progress { get; set; } = "正在准备逐字稿精校…";
        public string Status => IsCancelling
            ? L.T(mode == AiEngineMode.CloudApi ? "正在取消云端 API 精校…" : "正在取消本地 CLI 精校…")
            : Progress;
        public void Dispose() => Source.Dispose();
    }
    private readonly Dictionary<string, PolishRun> polishRuns = [];
    private readonly SemaphoreSlim polishSlot = new(1, 1);
    public PolishRun? PolishRunFor(string id) => polishRuns.GetValueOrDefault(id);

    public void CancelPolish(string id)
    {
        ui.VerifyAccess();
        if (PolishRunFor(id) is not { IsCancelling: false } run) return;
        run.Cancel();
        PolishChanged?.Invoke();
    }

    // Keep review/retry material in memory only. A retry cannot move a prompt from a
    // local CLI to the cloud or to a different destination after a settings change.
    internal sealed record PolishTarget(string? Id, string? Preset, string? Url, string? Model, CliBridgeConfig? Cli);
    private PolishTarget CurrentPolishTarget()
    {
        if (Settings.AiMode == AiEngineMode.LocalCli) return new(null, null, null, null, CliBridge.FromSettings(Settings));
        var p = Ai.Current;
        return new(p?.Id, p?.Preset, p?.BaseUrl, p?.Model, null);
    }

    internal sealed class PolishReview(PolishTarget target)
    {
        internal PolishTarget Target { get; } = target;
        internal Queue<TranscriptPolish.PolishSuggestion> Pending { get; } = new();
        internal TranscriptPolish.PolishRetry? Retry { get; set; }
        internal int Failed { get; set; }
    }
    private readonly Dictionary<string, PolishReview> reviews = [];
    internal PolishReview? ReviewFor(string id) => reviews.GetValueOrDefault(id);

    internal TranscriptPolish.PolishChangeResult? DecidePolish(string id, TranscriptPolish.PolishSuggestion shown, bool accept)
    {
        ui.VerifyAccess();
        if (PolishRunFor(id) != null || ReviewFor(id) is not { } review ||
            !review.Pending.TryPeek(out var next) || next != shown) return null;
        var result = accept ? TranscriptPolish.ApplySuggestion(Store, id, next) : null;
        review.Pending.Dequeue();
        if (review.Pending.Count == 0 && review.Retry == null) reviews.Remove(id);
        if (accept && result?.Success == true) Learning.RecordDiff(next.Before, next.After, "polish");
        PolishChanged?.Invoke();
        return result;
    }

    public async Task<TranscriptPolish.PolishResult> PolishTranscriptAsync(string sessionId, CancellationToken ct = default, bool retryFailed = false)
    {
        ui.VerifyAccess();
        if (polishRuns.ContainsKey(sessionId))
            return new(false, 0, 0, 0, L.T("本场会议正在精校逐字稿。"));
        var mode = Settings.AiMode;
        if (mode == AiEngineMode.CloudApi && !Ai.HasKey)
            return new(false, 0, 0, 0, L.T("尚未配置云端 API Key。"));
        if (mode == AiEngineMode.LocalCli && !CliBridgeReady)
            return new(false, 0, 0, 0, L.T("本地 CLI 未配置，请前往设置。"));

        var target = CurrentPolishTarget();
        var previous = ReviewFor(sessionId);
        var retry = retryFailed ? previous?.Retry : null;
        if (retryFailed && (retry == null || previous?.Target != target))
            return new(false, 0, 0, 0, L.T("精校结果已过期，请重新精校。"));
        using var run = new PolishRun(mode, ct);
        polishRuns.Add(sessionId, run);
        var token = run.Source.Token;
        var acquired = false;
        try
        {
            PolishChanged?.Invoke();
            await polishSlot.WaitAsync(token);
            acquired = true;
            token.ThrowIfCancellationRequested();

            void Progress(string message) => Ui(() =>
            {
                if (PolishRunFor(sessionId) != run || run.IsCancelling) return;
                run.Progress = message;
                PolishChanged?.Invoke();
            });

            if (CurrentPolishTarget() != target || Store.Get(sessionId) == null)
                return new(false, 0, 0, 0, L.T("精校结果已过期，请重新精校。"));
            Func<string, Func<bool>, CancellationToken, Task<string>> runner;
            int maxChunkChars;
            if (mode == AiEngineMode.CloudApi)
            {
                maxChunkChars = TranscriptPolish.DefaultCloudChunkChars;
                runner = (prompt, stillCurrent, c) => Ai.Chat(
                    prompt,
                    "Output only the strict JSON object with the edits array.",
                    AiClient.Priority.Notes,
                    json: true,
                    maxTokens: 4096,
                    timeout: TimeSpan.FromSeconds(90),
                    ct: c,
                    temperature: 0.1,
                    allowThinking: false,
                    canSend: () => CurrentPolishTarget() == target && stillCurrent());
            }
            else
            {
                var config = target.Cli!;
                if (!config.IsReady) return new(false, 0, 0, 0, L.T("本地 CLI 未配置，请前往设置。"));
                maxChunkChars = Math.Min(TranscriptPolish.DefaultCliChunkChars, Math.Max(3000, config.RecommendedMaxChunkChars / 2));
                var cliRunner = CliBridge.CreateRunner(config);
                runner = (prompt, stillCurrent, c) => CurrentPolishTarget() == target && stillCurrent()
                    ? cliRunner.RunAsync(prompt, c) : throw new InvalidOperationException();
            }

            var result = await Task.Run(() => retry == null
                ? TranscriptPolish.PolishGuardedAsync(Store, sessionId, runner, Glossary, maxChunkChars, Progress, token)
                : TranscriptPolish.RetryGuardedAsync(Store, sessionId, retry, runner, Progress, token), token);
            if (Store.Get(sessionId) != null)
            {
                if (result.EditedCount > 0 && Store.Snapshot(sessionId) is { } polishedSnap)
                {
                    foreach (var line in polishedSnap.Lines)
                    {
                        if (line.Polish?.Before is { Length: > 0 } before && line.Polish.After is { Length: > 0 } after && before != after)
                            Learning.RecordDiff(before, after, "polish");
                    }
                }
                var review = retry == null ? new PolishReview(target) : previous!;
                foreach (var suggestion in result.Suggestions) review.Pending.Enqueue(suggestion);
                review.Retry = result.Retry;
                review.Failed = result.Retry?.ChunkCount ?? 0;
                if (review.Pending.Count == 0 && review.Retry == null) reviews.Remove(sessionId);
                else reviews[sessionId] = review;
            }
            return result;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return new(false, 0, 0, 0, L.T("已取消逐字稿精校。"));
        }
        catch (Exception e)
        {
            Log.Debug($"polish: {mode} failed ({e.GetType().Name})");
            return new(false, 0, 0, 0, L.F("逐字稿精校失败：{0}", e.Message));
        }
        finally
        {
            if (acquired) polishSlot.Release();
            polishRuns.Remove(sessionId);
            PolishChanged?.Invoke();
        }
    }

    internal TranscriptPolish.PolishChangeResult UndoPolish(string sessionId)
    {
        ui.VerifyAccess();
        if (PolishRunFor(sessionId) != null) return new(0, 1, false);
        reviews.Remove(sessionId);
        var change = TranscriptPolish.UndoLast(Store, sessionId);
        PolishChanged?.Invoke();
        return change;
    }

    public Task<NotesImportResult> GenerateNotesViaCloudAsync(string sessionId, CancellationToken ct = default) =>
        GenerateNotesAsync(sessionId, AiEngineMode.CloudApi, ct);
    public Task<NotesImportResult> GenerateNotesViaCliAsync(string sessionId, CancellationToken ct = default) =>
        GenerateNotesAsync(sessionId, AiEngineMode.LocalCli, ct);

    private async Task<NotesImportResult> GenerateNotesAsync(string sessionId, AiEngineMode mode, CancellationToken ct)
    {
        ui.VerifyAccess();
        if (notesRuns.ContainsKey(sessionId) || Notes.GeneratingId == sessionId)
            return new(false, L.T("本场会议正在整理纪要。"));
        using var run = new NotesRun(mode, ct);
        notesRuns.Add(sessionId, run);
        var token = run.Source.Token;
        var acquired = false;
        try
        {
            NotesChanged?.Invoke();
            await notesSlot.WaitAsync(token);
            acquired = true;
            token.ThrowIfCancellationRequested();
            void Progress(string message) => Ui(() =>
            {
                if (NotesRunFor(sessionId) != run || run.IsCancelling) return;
                run.Progress = message;
                NotesChanged?.Invoke();
            });
            // Select the template on its owner thread; even waiting on the store lock belongs off it.
            var templateId = await Task.Run(() => Store.Get(sessionId)?.TemplateId, token);
            token.ThrowIfCancellationRequested();
            var customTemplates = MyTemplates.ToList();
            var template = NoteTemplates.Find(templateId ?? Settings.DefaultTemplateId, customTemplates);
            NotesImportResult result;
            if (mode == AiEngineMode.CloudApi)
            {
                result = await Notes.Update(sessionId, final: true, ct: token, selectedTemplate: template,
                    onProgress: Progress, keepExistingActive: true, customTemplates: customTemplates);
            }
            else
            {
                var config = CliBridge.FromSettings(Settings);
                if (!config.IsReady) return new(false, L.T("本地 CLI 未配置，请前往设置。"));
                var presetName = CliBridge.FindPreset(config.PresetId).Name;
                var cliLabel = string.IsNullOrWhiteSpace(config.Model) ? presetName : $"{presetName} · {config.Model.Trim()}";
                result = await NotesWorkshop.GenerateWithRunnerAsync(Store, sessionId, CliBridge.CreateRunner(config),
                    template, Glossary, language: "Simplified Chinese", maxChunkChars: config.RecommendedMaxChunkChars,
                    onProgress: Progress, ct: token, engineLabel: cliLabel, keepExistingActive: true, customTemplates: customTemplates);
            }
            // The engine has decided the commit outcome; a later click can't change that result.
            if (result.Success)
            {
                if (mode == AiEngineMode.LocalCli && Notes.ShownId == sessionId) Notes.Show(sessionId);
                Say(!result.IsAdopted && result.VersionSeq > 0
                    ? L.F("已生成新版本 v{0}（原采用版已保留）", result.VersionSeq)
                    : L.F("纪要已生成：{0} 个议题，{1} 项待办", result.TopicCount, result.TodoCount));
            }
            return result;
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            throw new OperationCanceledException(token);
        }
        catch (Exception e)
        {
            Log.Debug($"notes: {mode} failed ({e.GetType().Name})");
            return new(false, e.Message);
        }
        finally
        {
            // CancelAsync marks the token immediately, but tearing down HTTP/processes may take longer.
            try { await run.CancellationCallbacks; }
            catch (Exception e) { Log.Debug($"notes: cancellation callback failed ({e.GetType().Name})"); }
            notesRuns.Remove(sessionId);
            if (acquired) notesSlot.Release();
            NotesChanged?.Invoke();
        }
    }

    public static IReadOnlyList<string> SystemLanguages()
    {
        try { return Windows.System.UserProfile.GlobalizationPreferences.Languages.ToArray(); }
        catch { return [System.Globalization.CultureInfo.CurrentUICulture.Name]; }
    }

    public AppModel(bool preview = false)
    {
        L.SetLanguage(Settings.UiLanguage);
        idleReclaimer = new IdleMemoryReclaimer(IsSpeechEngineBusy, ReleaseIdleModels);
        Imports = new MediaImportQueue(this, ui);
        Notices = new NoticeService(Settings, () => App.Updates.Version);
        Store.SaveFailed += id => Ui(() =>
        {
            if (!Store.HasFailedSave(id)) return;
            Say(L.T("会议记录未写入磁盘，正在自动重试。请检查磁盘空间或写入权限。"));
            StateChanged?.Invoke();
        });
        if (!preview && MeetingAudioStore.HasPendingRecovery(Store, Paths.Recordings))
        {
            var recoverLegacy = Settings.SaveMeetingAudio;
            _ = Task.Run(() =>
            {
                var report = MeetingAudioStore.RecoverInterruptedRecordings(
                    Store,
                    Paths.Recordings,
                    recoverLegacy,
                    onStatus: (id, status) => Ui(() =>
                    {
                        if (status == RecordingStatus.Saved) recordingStatus.Remove(id);
                        else recordingStatus[id] = status;
                        StateChanged?.Invoke();
                    }));
                Ui(() =>
                {
                    if (report.RecoveredCount > 0)
                    {
                        Say(L.F("已恢复 {0} 场会议录音。", report.RecoveredCount));
                        StateChanged?.Invoke();
                    }
                    if (report.FailedCount == 0) return;
                    foreach (var id in report.FailedSessionIds) recordingStatus[id] = RecordingStatus.RetryPending;
                    Say(L.F("{0} 场录音仍待恢复。请检查空间和权限后重启听记。", report.FailedCount));
                    StateChanged?.Invoke();
                });
            });
        }
        if (!preview)
        {
            // Quietly check announcements 10 s after launch, then every 6 h.
            noticeTimer = new System.Threading.Timer(_ => _ = RefreshNoticesQuietlyAsync(), null,
                TimeSpan.FromSeconds(10), TimeSpan.FromHours(6));
        }
        // Keep the API configuration for later, but never expose it to meeting engines in CLI mode.
        Ai.Provider = Settings.CloudProvider;
        Ai.Refresh();
        Translator = new TranslationService(Ai) { CanSend = () => Settings.TranslationOn };
        // Live notes stay disabled; translation and speaker inference have independent consent.
        Notes = new NotesEngine(Ai, Store) { Template = TemplateFor, Terms = Glossary, Live = () => false };
        Translator.Terms = Glossary;
        Glossary.DialectTolerance = Settings.GlossaryDialectTolerance;
        // Groups limited to some templates count only in those meetings: the one being heard now,
        // else (imports, the try-it box) the default template.
        Glossary.CurrentTemplate = () => LiveSessionId is { } live ? TemplateFor(Store.Get(live)).Id : Settings.DefaultTemplateId;
        Ai.Changed += () => Ui(() => StateChanged?.Invoke());
        Notes.Changed += () => Ui(() => NotesChanged?.Invoke());
        if (!preview)
        {
            var settingsChanged = false;
            if (BuiltInGlossaries.SeedMissing(Glossary, Settings)) settingsChanged = true;
            if (CliBridge.TryAutoConfigure(Settings)) settingsChanged = true;
            if (settingsChanged) Settings.Save();
            if (Ai.State == AiClient.KeyState.Unchecked) _ = Ai.Check();
            if (Models.Ready) loading = Task.Run(Load);
            else _ = Task.Run(async () =>
            {
                if (await Models.TryImportBundledAsync() > 0 && Models.Ready)
                    loading ??= Task.Run(Load);
            });
        }
    }

    private void Ui(Action a)
    {
        if (ui.CheckAccess()) a();
        else ui.BeginInvoke(a);
    }

    /// Builds the speech and meeting engines lazily so opening the app to read notes does not pin
    /// ~340 MB of native ONNX weights until listening or importing actually starts.
    private void Load()
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var rec = new Recognizer(Models, language: Settings.SpeechLanguage, eagerLoad: false)
        {
            Fix = text => Settings.GlossaryOn ? Glossary.FixWithDetails(text) : (text, []),
        };
        var listen = new ListenEngine(rec, Models);
        // Voiceprints load on first use and are shared with offline media imports.
        Voiceprints? Prints() => GetVoiceprints();
        var tagger = new SpeakerTagger(Prints);
        // A long stretch holding two people (no pause between them) is cut where the voice changes.
        listen.TurnsWithPrints = (samples, heard) =>
        {
            if (!Settings.SpeakerVoices || Prints() is not { } p) return new TurnFinder.TurnResult([], []);
            var finder = new TurnFinder(p.Embed, tagger.Nearest);
            return finder.Find(samples, heard.SentenceEnds());
        };
        var meeting = new MeetingController(Settings, Store, Translator, Notes, listen, SystemLanguages,
            tagger, new SpeakerNamer(Ai, Store, () => Settings.CanGuessSpeakerNames));
        meeting.SubtitleChanged += s => Ui(() => Subtitle?.Invoke(s));
        meeting.LineChanged += id => Ui(() => LineChanged?.Invoke(id));
        meeting.StateChanged += () =>
        {
            if (meeting.IsListening) idleReclaimer.MarkActive();
            else idleReclaimer.ScheduleIfIdle();
            Ui(() => StateChanged?.Invoke());
        };
        meeting.PostWorkChanged += () =>
        {
            if (meeting.IsPostProcessing) idleReclaimer.MarkActive();
            else idleReclaimer.ScheduleIfIdle();
        };
        meeting.RecordingStatusChanged += OnRecordingStatus;
        meeting.Error += m => Ui(() => Toast?.Invoke(m));
        meeting.EndPending += p => Ui(() => EndPending?.Invoke(p));
        meeting.Redo = (slice, lines, step) => Prints() is { } vp ? MeetingRedo.Run(slice, lines, vp.Embed, rec.Recognize, step) : null;
        meeting.CheckLine = CheckLine;
        meeting.Redone += (id, relabelled, split) => Ui(() => Toast?.Invoke(
            L.F("已用整场录音重新校对了发言人：{0} 句有调整{1}，纪要会随之更新。", relabelled + split, (split > 0 ? $"（其中 {split} 句拆成了两个人）" : ""))));
        Recognizer = rec;
        Meeting = meeting;
        Log.Debug($"app: speech engines wired (lazy) in {watch.ElapsedMilliseconds} ms");
    }

    /// Makes sure the engines exist: false when the models still need downloading.
    public async Task<bool> EnsureEngines()
    {
        if (Meeting != null) return true;
        if (!Models.Ready) return false;
        loading ??= Task.Run(Load);
        try { await loading; }
        catch (Exception e)
        {
            loading = null;
            Log.Debug($"app: recognizer failed {e.Message}");
            Toast?.Invoke(L.T("识别模型加载失败：") + e.Message);
            return false;
        }
        return Meeting != null;
    }

    /// Developer switch (--feed): listen to this audio file instead of the PC, at real speed.
    public string? FeedFile { get; set; }
    /// Developer switch (--feed-mic): the microphone channel from this file too (with --feed), e.g. the
    /// video as a microphone hears it from the speakers.
    public string? FeedMicFile { get; set; }

    public async Task<bool> StartListening()
    {
        if (IsListening) return true;
        if (!await EnsureEngines()) return false;
        idleReclaimer.MarkActive();
        // Warm up the ONNX recognizer off the UI thread so the first spoken sentence decodes immediately.
        if (Recognizer is { IsLoaded: false } rec)
        {
            try { await Task.Run(rec.WarmUp); }
            catch (Exception e)
            {
                Log.Debug($"app: recognizer warm-up failed {e.Message}");
                Toast?.Invoke(L.T("识别模型加载失败：") + e.Message);
                idleReclaimer.ScheduleIfIdle();
                return false;
            }
        }
        IAudioSource source;
        if (FeedFile != null)
            source = FeedMicFile != null ? new BothEnds(new FileSource(FeedFile), new FileSource(FeedMicFile)) : new FileSource(FeedFile);
        else
        {
            // Both ends of the meeting, each recognized on its own: the far side on PC speakers
            // and the local microphone can talk at once.
            IAudioSource? mic = Settings.ListenMic && DefaultDevices.Mics().Count > 0 ? new MicSource(ListenMicId) : null;
            if (mic != null && Settings.MicAutoGain) mic = new NormalizedAudioSource(mic);
            source = new BothEnds(new SteadySource(new LoopbackSource()), mic);
        }
        Meeting!.Start(source);
        StateChanged?.Invoke();
        return true;
    }

    /// The room's microphone: the one chosen, else the current system default microphone.
    public string? ListenMicId() =>
        Settings.ListenMicId is { } chosen && DefaultDevices.Active(chosen) ? chosen : DefaultDevices.DefaultMicId();

    public void StopListening()
    {
        var finishedId = LiveSessionId;
        Meeting?.Stop();
        idleReclaimer.ScheduleIfIdle();
        StateChanged?.Invoke();
        if (finishedId != null && Settings.AutoCliNotesOnEnd && ActiveCliReady)
        {
            var snap = Store.Snapshot(finishedId);
            if (snap is { HasContent: true })
                _ = GenerateNotesViaCliAsync(finishedId);
        }
    }

    public void KeepGoing() => Meeting?.KeepGoing();

    /// The translation switch (panel, tray menu, settings): one place, so they all agree.
    public void SetTranslation(bool on)
    {
        if (Settings.TranslationOn == on) return;
        Settings.TranslationOn = on;
        SaveSettings();
        if (on) Meeting?.TranslationResumed();
    }

    /// Who said a line of the live meeting ("发言人 2", a name, or 发言人) and their number, if shown.
    public (string Who, int? Number) SpeakerOf(string? lineId)
    {
        if (lineId == null || LiveSessionId is not { } id || Store.Snapshot(id) is not { } s) return (L.T("发言人"), null);
        var line = s.Lines.FirstOrDefault(l => l.Id == lineId);
        if (line == null) return (L.T("发言人"), null);
        var numbers = SpeakerLabels.Numbers(s.Lines);
        var names = SpeakerLabels.Names(s);
        int? number = numbers.TryGetValue(lineId, out var n) ? n : null;
        var label = line.Speaker == "me" ? L.T("我") : number is { } speaker
            ? names.GetValueOrDefault(speaker) ?? L.F("发言人 {0}", speaker) : L.T("发言人");
        return (label, number);
    }

    /// The glossary's AI check: only for a line with words that sound close to a term, and only
    /// corrections into the glossary's spellings are taken.
    private async Task<List<LineFix>?> CheckLine(string text)
    {
        if (!Settings.GlossaryAiCheck || !Settings.GlossaryOn || !Ai.Usable) return null;
        var template = Glossary.CurrentTemplate();
        var suspects = Glossary.Suspects(text, template);
        if (suspects.Count == 0) return null;
        var terms = Glossary.ActiveTerms(template);
        var reply = await Ai.Chat(GlossaryAiCheck.Prompt(text, suspects, terms), "Judge each word.", AiClient.Priority.Notes,
            json: true, maxTokens: 300, timeout: TimeSpan.FromSeconds(20), temperature: 0,
            canSend: () => Settings.GlossaryAiCheck && Settings.GlossaryOn);
        var fixes = GlossaryAiCheck.Corrections(reply, suspects);
        Log.Debug($"glossary: AI check on {suspects.Count} suspect(s), {(fixes == null ? "no change taken" : $"{fixes.Count} correction(s)")}");
        return fixes;
    }

    /// A short message at the corner of the screen.
    public void Say(string message) => Ui(() => Toast?.Invoke(message));

    /// A misheard word written right everywhere in one meeting: each line holding it is corrected
    /// (and marked, as glossary corrections are), and optionally the generated notes too.
    /// Returns how many places changed.
    public int CorrectMeeting(string sessionId, string heard, string right, bool includeNotes = false)
    {
        if (heard.Length == 0 || heard == right) return 0;
        var changed = new List<TranscriptLine>();
        var count = 0;
        var notesTouched = false;
        Store.Mutate(sessionId, s =>
        {
            foreach (var l in s.Lines)
            {
                if (!l.Src.Contains(heard)) continue;
                count += Glossary.CountOf(l.Src, heard);
                l.ManuallyEdited = true;
                l.Src = l.Src.Replace(heard, right);
                l.Fixes = LineFix.Merge(l.Fixes, [new LineFix { From = heard, To = right }]);
                changed.Add(l);
            }
            if (includeNotes && s.Notes != null)
            {
                var nCount = ReplaceInNotes(s.Notes, heard, right);
                if (nCount > 0) { count += nCount; notesTouched = true; }
            }
        });
        foreach (var l in changed.Where(l => l.Dst != null && Settings.TranslationOn))
        {
            var line = l;
            _ = Task.Run(async () =>
            {
                var dst = await Translator.Translate(line.Src, line.SrcLang, line.DstLang, TranslationService.Kind.Sentence);
                if (dst != null) Store.Mutate(sessionId, _ => line.Dst = dst);
            });
        }
        if (notesTouched)
        {
            Store.SyncActiveNotesVersion(sessionId);
            Ui(() => NotesChanged?.Invoke());
        }
        if (count > 0) Learning.RecordExplicit(heard, right, "manual");
        return count;
    }

    /// Updates a term inside a meeting's notes (in-place edit) and optionally replaces old spellings
    /// across both transcript lines and generated notes. Returns total replacements made.
    public int UpdateMeetingTerm(string sessionId, string oldName, string newName, string newNote, IReadOnlyList<string> newHeard, bool replaceInMeeting)
    {
        newName = newName.Trim();
        if (newName.Length == 0) return 0;
        var heardList = newHeard.Select(h => h.Trim()).Where(h => h.Length > 0 && h != newName).Distinct().ToList();
        var replacements = new List<string>();
        if (replaceInMeeting)
        {
            if (oldName.Length > 0 && oldName != newName) replacements.Add(oldName);
            foreach (var h in heardList)
                if (!replacements.Contains(h)) replacements.Add(h);
        }
        var total = 0;
        Store.Mutate(sessionId, s =>
        {
            if (s.Notes != null)
            {
                var target = s.Notes.Terms.FirstOrDefault(t => t.Name == oldName);
                if (target != null)
                {
                    target.Name = newName;
                    target.Note = newNote.Trim();
                    target.Heard = heardList;
                }
                foreach (var from in replacements)
                    total += ReplaceInNotes(s.Notes, from, newName);
            }
            if (replaceInMeeting)
            {
                foreach (var from in replacements)
                {
                    foreach (var l in s.Lines)
                    {
                        if (!l.Src.Contains(from)) continue;
                        total += Glossary.CountOf(l.Src, from);
                        l.ManuallyEdited = true;
                        l.Src = l.Src.Replace(from, newName);
                        l.Fixes = LineFix.Merge(l.Fixes, [new LineFix { From = from, To = newName }]);
                    }
                }
            }
        });
        Store.SyncActiveNotesVersion(sessionId);
        Ui(() => NotesChanged?.Invoke());
        return total;
    }

    private static int ReplaceInNotes(MeetingNotes notes, string from, string to)
    {
        if (from.Length == 0 || from == to) return 0;
        var count = 0;
        string Sub(string text)
        {
            if (string.IsNullOrEmpty(text) || !text.Contains(from)) return text;
            count += Glossary.CountOf(text, from);
            return text.Replace(from, to);
        }

        if (notes.Title != null) notes.Title = Sub(notes.Title);
        notes.Summary = Sub(notes.Summary);
        foreach (var topic in notes.Topics)
        {
            topic.Title = Sub(topic.Title);
            topic.Summary = Sub(topic.Summary);
            for (var i = 0; i < topic.Points.Count; i++) topic.Points[i] = Sub(topic.Points[i]);
            if (topic.Fishbone != null)
            {
                topic.Fishbone.Question = Sub(topic.Fishbone.Question);
                foreach (var b in topic.Fishbone.Branches)
                {
                    b.Label = Sub(b.Label);
                    b.Detail = Sub(b.Detail);
                }
            }
        }
        void SubItems(List<NoteItem> items)
        {
            foreach (var it in items)
            {
                it.Text = Sub(it.Text);
                if (it.Owner != null) it.Owner = Sub(it.Owner);
            }
        }
        SubItems(notes.Conclusions);
        SubItems(notes.Todos);
        if (notes.Sections != null)
            foreach (var sec in notes.Sections) SubItems(sec.Items);
        return count;
    }

    /// Names a voice in a meeting; every view of its notes redraws with the name.
    public void RenameVoice(string sessionId, int voice, string name)
    {
        UiWatch.Time("rename voice", () =>
        {
            Store.SetVoiceName(sessionId, voice, name);
            NotesChanged?.Invoke();
        });
    }

    /// Names a merged speaker group (one or more raw voices) atomically.
    public void RenameVoices(string sessionId, IEnumerable<int> voices, string name)
    {
        UiWatch.Time("rename voices", () =>
        {
            Store.SetVoiceNames(sessionId, voices, name);
            NotesChanged?.Invoke();
        });
    }

    public void SaveSettings()
    {
        if (!Settings.TrySave()) Say(L.T("设置仅本次生效，请检查磁盘空间或写入权限。"));
        StateChanged?.Invoke();
    }

    public async Task RefreshNoticesQuietlyAsync()
    {
        var important = await Notices.RefreshAsync().ConfigureAwait(false);
        // Never interrupt a live meeting with a toast; the bell badge lights up quietly instead.
        if (important.Count > 0 && !IsListening)
            Say($"重要通知：{important[0].Title}");
    }

    public void Shutdown()
    {
        idleReclaimer.Dispose();
        noticeTimer?.Dispose();
        Imports.CancelAll();
        foreach (var id in notesRuns.Keys.ToArray()) CancelNotes(id);
        foreach (var id in polishRuns.Keys.ToArray()) CancelPolish(id);
        if (IsListening) Meeting!.Stop();
        Store.Flush();
        Recognizer?.Dispose();
        lock (voiceprintsGate) { sharedVoiceprints?.Dispose(); sharedVoiceprints = null; }
    }
}
