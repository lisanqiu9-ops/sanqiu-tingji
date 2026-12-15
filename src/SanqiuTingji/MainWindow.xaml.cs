using SanqiuTingji.Localization;
using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Microsoft.Win32;

namespace SanqiuTingji.App;

/// The meeting records: every meeting with its notes and bilingual transcript. Rename, write the
/// notes again, export to Markdown, delete.
public partial class MainWindow : Window
{
    private readonly AppModel model;
    private readonly ObservableCollection<LineVM> lines = [];
    private string? selected;
    private bool refreshingList;
    private int searchRevision;
    /// A search hit: in the notes, a range of one of their text boxes; in the transcript (whose lines are
    /// only made while in view), the line, which of its two texts, and which hit in that text.
    private sealed record SearchMatch(SelectableText? Box, System.Windows.Documents.TextRange? Range, int Line = -1, bool InDst = false, int Nth = 0)
    {
        public bool Notes => Box != null;
    }
    private readonly List<SearchMatch> searchMatches = [];
    /// What the transcript's lines highlight as they come into view.
    private string highlighted = "";
    private int searchIndex = -1;
    private string appliedQuery = "";
    private string? appliedSession;
    private readonly System.Windows.Threading.DispatcherTimer searchTimer = new() { Interval = TimeSpan.FromMilliseconds(180) };
    /// While a meeting runs the store changes several times a second (each line, each translation).
    /// Redrawing the list and the details for each kept the window busy most of the time and every
    /// click waited (issue #1): the list follows at most once a second, and not while minimised.
    private readonly System.Windows.Threading.DispatcherTimer listTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private DateTime listShown;
    private bool listPending;
    /// What the notes on show were built from: unchanged, they aren't built again.
    private string? notesKey;
    private int glossaryRevision;
    private readonly System.Windows.Threading.DispatcherTimer cliTickTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private Session? shownSession;
    private Session? pendingTranscript;
    private int storeRefreshQueued;
    private sealed record NotesOutcome(bool Saved, string Message, bool Failed = false);
    private readonly Dictionary<string, NotesOutcome> notesOutcomes = [];
    private readonly System.Windows.Threading.DispatcherTimer toastTimer = new() { Interval = TimeSpan.FromSeconds(2.6) };
    private bool cliAnimRunning;

    public MainWindow(AppModel model)
    {
        this.model = model;
        InitializeComponent();
        Native.ApplyLiquidGlass(this, dark: false);
        searchTimer.Tick += (_, _) => { searchTimer.Stop(); RefreshList(); };
        listTimer.Tick += (_, _) => { listTimer.Stop(); RefreshList(); };
        cliTickTimer.Tick += (_, _) => UpdateCliProgressClock();
        toastTimer.Tick += (_, _) => HideGlassToast();
        InitAudioPlayback();
        InitMemosPane();
        InitMediaImport();
        InitNotices();
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.F && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
            {
                SearchBox.Focus();
                SearchBox.SelectAll();
                e.Handled = true;
            }
        };
        Closed += (_, _) => { librarySearch?.Cancel(); model.PolishChanged -= RefreshPolishControls; DisposeAudioPlayback(); DisposeMediaImport(); DisposeNotices(); memoHighlightTimer?.Stop(); model.NotesChanged -= RefreshNotesControls; model.Store.Changed -= QueueStoreRefresh; searchTimer.Stop(); listTimer.Stop(); cliTickTimer.Stop(); toastTimer.Stop(); StopCliMotion(); };
        StateChanged += (_, _) =>
        {
            UpdateMaximizeChrome();
            if (WindowState != WindowState.Minimized && listPending) RefreshList();
        };
        Loaded += (_, _) =>
        {
            UpdateMaximizeChrome();
            UpdateScopeThumb(animate: false);
            UpdateTabThumb(animate: false);
        };
        UiText.Set(this, "Title", () => $"{Brand.Name} · 会议记录");
        Icon = Icons.Mark(64, false);
        Logo.Source = Icons.Mark(52, false);
        AppName.Text = Brand.Name;
        // Roomy by default, but never bigger than the screen it opens on.
        var area = SystemParameters.WorkArea;
        Width = Math.Min(Width, area.Width * 0.92);
        Height = Math.Min(Height, area.Height * 0.92);
        LinesList.ItemsSource = lines;
        PropertyChangedEventManager.AddHandler(L.Instance, LanguageChanged, "Item[]");
        model.Store.Changed += QueueStoreRefresh;
        model.NotesChanged += RefreshNotesControls;
        model.PolishChanged += RefreshPolishControls;
        // 加入词库 buttons in the notes show what the glossary knows.
        model.Glossary.Changed += () => Dispatcher.BeginInvoke(() => { glossaryRevision++; RefreshSelectedDetails(); });
        Refresh();
    }

    private void LanguageChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e) => Refresh();

    public void Refresh()
    {
        AppName.Text = Brand.Name;
        UiText.Set(ListenBtn, "Content", () => model.IsListening ? L.T("结束收听") : L.T("开始收听"));
        ListenBtn.Style = (Style)FindResource(model.IsListening ? "OnAirBtn" : "PrimaryBtn");
        PauseBtn.Visibility = model.IsListening ? Visibility.Visible : Visibility.Collapsed;
        UiText.Set(PauseBtn, "Content", () => model.IsPaused ? L.T("继续收听") : L.T("暂停收听"));
        UiText.Set(TopLivePill, "Content", () => model.IsPaused ? L.T("已暂停 · 展开实时面板") : L.T("正在后台收听 · 点击展开实时面板"));
        TopLivePill.Visibility = model.IsListening ? Visibility.Visible : Visibility.Collapsed;
        RequestList();
    }

    private void Pause_Click(object sender, RoutedEventArgs e) => model.SetPaused(!model.IsPaused);

    private void Min_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void Max_Click(object sender, RoutedEventArgs e) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void UpdateMaximizeChrome()
    {
        if (RootShell == null) return;
        var max = WindowState == WindowState.Maximized;
        var b = SystemParameters.WindowResizeBorderThickness;
        RootShell.Margin = max ? new Thickness(b.Left + 2, b.Top + 2, b.Right + 2, b.Bottom + 2) : new Thickness(0);
        if (MaxGlyph != null) MaxGlyph.Text = max ? "\uE923" : "\uE922";
    }

    public void ShowGlassToast(string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        Dispatcher.BeginInvoke(() =>
        {
            toastTimer.Stop();
            GlassToastText.Text = message;
            GlassToast.Visibility = Visibility.Visible;
            Motion.PopIn(GlassToast, offsetY: 10, fromScale: 0.96, ms: 200);
            toastTimer.Start();
        });
    }

    private void HideGlassToast()
    {
        toastTimer.Stop();
        if (GlassToast.Visibility == Visibility.Visible) Motion.FadeOut(GlassToast, ms: 180);
    }

    private void ScopeTrack_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateScopeThumb(animate: false);
    private void TabTrack_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateTabThumb(animate: false);

    private void UpdateScopeThumb(bool animate)
    {
        if (ScopeThumb == null || ScopeTrack == null) return;
        RadioButton? active = ActiveScope.IsChecked == true ? ActiveScope : AllScope.IsChecked == true ? AllScope : ArchivedScope;
        if (active != null) Motion.MoveSegmentedThumb(ScopeThumb, ScopeTrack, active, animate);
    }

    private void UpdateTabThumb(bool animate)
    {
        if (TabThumb == null || TabTrack == null) return;
        RadioButton active = TabNotes.IsChecked == true ? TabNotes
            : TabLines.IsChecked == true ? TabLines
            : TabMemos.IsChecked == true ? TabMemos : TabAudio;
        Motion.MoveSegmentedThumb(TabThumb, TabTrack, active, animate);
    }

    private void ClearSearch_Click(object sender, RoutedEventArgs e)
    {
        SearchBox.Text = "";
        SearchBox.Focus();
    }

    /// The list and details again, soon: now if they were last drawn over a second ago, else once
    /// that second is up; when the window is minimised, as it comes back.
    private void QueueStoreRefresh()
    {
        if (Interlocked.Exchange(ref storeRefreshQueued, 1) != 0) return;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, new Action(() =>
        {
            Interlocked.Exchange(ref storeRefreshQueued, 0);
            RequestList();
        }));
    }

    private void RequestList()
    {
        listPending = true;
        // Do not starve a long-running query by restarting it for every live update.
        // New keywords and scope changes still cancel immediately via RefreshList.
        if (WindowState == WindowState.Minimized || listTimer.IsEnabled || librarySearch != null) return;
        var wait = listShown + listTimer.Interval - DateTime.Now;
        if (wait <= TimeSpan.Zero) RefreshList();
        else
        {
            listTimer.Interval = wait;
            listTimer.Start();
        }
    }

    private void Live_Click(object sender, RoutedEventArgs e) => ((App)Application.Current).ShowLive();

    private void Settings_Click(object sender, RoutedEventArgs e) => ((App)Application.Current).OpenSettings();

    private void LibrarySort_Click(object sender, RoutedEventArgs e)
    {
        model.Settings.LibrarySortByAdded = !model.Settings.LibrarySortByAdded;
        model.SaveSettings();
        RefreshList();
        ShowGlassToast(model.Settings.LibrarySortByAdded
            ? "已切换为「按最近添加/导入」排序"
            : "已切换为「按会议原始时间」排序");
    }

    private CancellationTokenSource? librarySearch;
    private void RefreshList()
    {
        listTimer.Stop();
        listTimer.Interval = TimeSpan.FromSeconds(1);
        listPending = false;
        listShown = DateTime.Now;
        librarySearch?.Cancel();
        librarySearch = null; // A cancelled scan no longer owns the next refresh, even on clear.
        var q = SearchBox.Text.Trim();
        SearchHint.Visibility = q.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (q.Length == 0) ShowLibraryRows(q, null);
        else SearchLibrary(q);
    }

    private async void SearchLibrary(string query)
    {
        using var request = new CancellationTokenSource();
        librarySearch = request;
        var ids = model.Store.All.Where(InLibraryScope).Select(s => s.Id).ToArray();
        try
        {
            var matches = await Task.Run(() => model.Store.Search(ids, query, request.Token), request.Token);
            if (request.IsCancellationRequested || request != librarySearch) return;
            ShowLibraryRows(query, matches);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception e)
        {
            Log.Debug($"library: search failed ({e.GetType().Name})");
            if (!request.IsCancellationRequested) ShowGlassToast(L.T("搜索未完成，请重试。"));
        }
        finally
        {
            if (librarySearch == request)
            {
                librarySearch = null;
                if (listPending && !request.IsCancellationRequested) RequestList();
            }
        }
    }

    private void ShowLibraryRows(string q, HashSet<string>? matchingIds)
    {
        var sortByAdded = model.Settings.LibrarySortByAdded;
        if (LibrarySortBtn != null)
        {
            LibrarySortBtn.Content = sortByAdded ? "↕ 最近添加" : "↕ 会议时间";
            LibrarySortBtn.ToolTip = sortByAdded
                ? "当前按最近添加/导入时间排序，点击切换为按会议原始时间排序"
                : "当前按会议原始录制时间排序，点击切换为按最近添加/导入时间排序";
        }
        var currentYear = DateTime.Now.Year;
        var ordered = sortByAdded
            ? model.Store.All.OrderByDescending(s => s.AddedAt).ThenByDescending(s => s.StartedAt)
            : model.Store.All.OrderByDescending(s => s.StartedAt).ThenByDescending(s => s.AddedAt);
        var rows = ordered
            .Where(InLibraryScope)
            .Where(s => matchingIds == null || matchingIds.Contains(s.Id) || DisplayTitle(s).Contains(q, StringComparison.OrdinalIgnoreCase))
            .Select(s =>
            {
                var local = s.StartedAt.ToLocalTime();
                var stamp = local.Year == currentYear
                    ? local.ToString("MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture)
                    : local.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture);
                return new SessionRow(s.Id, (s.Id == model.LiveSessionId ? "● " : "") + DisplayTitle(s),
                    $"{stamp} · {Minutes(s)} · {L.F("{0} 句", s.Lines.Count)}")
                {
                    Archived = model.Store.IsArchived(s.Id),
                    HasAudio = s.Id != model.LiveSessionId && SanqiuTingji.Audio.MeetingAudioStore.HasAudioFile(model.Store, s.Id),
                    UserNoteCount = s.UserNotes?.Count ?? 0,
                };
            })
            .ToList();
        var keep = selected;
        refreshingList = true;
        // Only counts and titles changed (a meeting running): those rows change in place. A new tree
        // would build every row again and drop the scroll position.
        if (!UpdateMeetingTree(rows, q)) BuildMeetingTree(rows, q);
        EmptyText.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        RenderLibraryEmpty(q);
        var shown = treeGroups.SelectMany(g => g.Children).ToList();
        var row = shown.FirstOrDefault(r => r.Id == keep) ?? shown.FirstOrDefault(r => r.Id == rows.FirstOrDefault()?.Id);
        if (row == null)
        {
            FinishTitleEdit();
            selected = null;
            shownSuggestion = null;
            PolishBefore.Text = PolishAfter.Text = "";
            shownSession = pendingTranscript = null;
            UpdateCliProgressBanner(false);
            lines.Clear();
            refreshingList = false;
            searchRevision++;
            ClearHighlights();
            searchMatches.Clear();
            SearchNavigation.Visibility = Visibility.Collapsed;
            Detail.Visibility = Visibility.Collapsed;
            return;
        }
        // A new list drops the selection; selecting the same meeting again keeps its tab.
        row.IsSelected = true;
        refreshingList = false;
        ShowDetail(row.Id, keepTab: true);
    }

    private static string Minutes(Session s)
    {
        var m = (int)Math.Round(s.Duration.TotalMinutes);
        return m < 1 ? L.T("不到 1 分钟") : L.F("{0} 分钟", m);
    }

    private void Session_Selected(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (!refreshingList && e.NewValue is SessionRow r) UiWatch.Time("open meeting", () => ShowDetail(r.Id, keepTab: false));
    }

    private void ShowDetail(string id, bool keepTab, bool forceSwitch = false)
    {
        var s = model.Store.Snapshot(id);
        if (s == null) { Detail.Visibility = Visibility.Collapsed; return; }
        var switched = forceSwitch || selected != id;
        if (switched)
        {
            FinishTitleEdit();
            LibraryError.Visibility = Visibility.Collapsed;
            OnSessionSwitchedForVersions(id);
        }
        selected = id;
        Detail.Visibility = Visibility.Visible;
        EmptyText.Visibility = Visibility.Collapsed;
        if (switched || !TitleBox.IsKeyboardFocused) TitleBox.Text = DisplayTitle(s);
        var memoMeta = s.UserNotes is { Count: > 0 } unMeta ? $" · {unMeta.Count} 条手记" : "";
        UiText.Set(MetaText, "Text", () => L.F("{0:yyyy年M月d日 HH:mm} · 时长 {1} · {2} 句{3}", s.StartedAt.ToLocalTime(), Minutes(s), s.Lines.Count, (s.Id == model.LiveSessionId ? " · 正在记录" : "")) + memoMeta + LibraryMeta(s.Id));
        if (switched) lines.Clear();
        shownSession = s;
        var versionState = LoadVersionState(id);
        var (viewingVer, activeVer, isPreview) = ResolveDisplayedVersion(id, versionState);
        var displayedNotes = viewingVer?.Notes ?? s.Notes;
        var chooseTab = !keepTab && switched;
        var preferNotes = displayedNotes is { IsEmpty: false } || model.NotesRunFor(id) != null || notesOutcomes.ContainsKey(id);
        var preferMemos = !preferNotes && s.Lines.Count == 0 && (s.UserNotes?.Count ?? 0) > 0;
        var source = new NoteSourceCheck(s);
        pendingTranscript = s;
        if ((chooseTab ? (!preferNotes && !preferMemos) : TabLines.IsChecked == true) || SearchBox.Text.Trim().Length > 0) SyncVisibleTranscript();
        RenderSpeakers(s);
        RefreshMemosPane(s, versionState, switched, source);
        RefreshAudioPane(s, switched);
        RenderTemplateBox(s);
        var isBusy = model.NotesRunFor(id) != null || model.Notes.GeneratingId == id;
        RenderVersionChrome(s, versionState, viewingVer, activeVer, isPreview, isBusy, source);
        RefreshNotesControls();
        RefreshPolishControls();
        var hasContent = s.HasContent;
        ExportBtn.Visibility = hasContent ? Visibility.Visible : Visibility.Collapsed;
        NotesTools.Visibility = hasContent ? Visibility.Visible : Visibility.Collapsed;
        var tabWillSwitch = chooseTab && (preferNotes ? TabNotes.IsChecked != true : preferMemos ? TabMemos.IsChecked != true : TabLines.IsChecked != true);
        if (switched && !tabWillSwitch) Motion.FadeIn(Detail, ms: 160);
        UiText.Set(NotesBtn, "ToolTip", () => s.Notes?.UpdatedAt is { } at
            ? L.F("保留已有版本并生成新纪要（当前采用版更新于 {0:M月d日 HH:mm}）", at.ToLocalTime())
            : model.Settings.AiMode == AiEngineMode.CloudApi
                ? (model.Ai.HasKey ? $"通过在线云端 API（{model.Ai.Describe}）生成纪要" : "在线云端 API 未配置，点击前往「设置 › AI 引擎」")
                : (model.CliBridgeReady ? $"通过本地 CLI（{CliBridge.FindPreset(model.Settings.CliNotesPreset).Name}）生成纪要" : "本地 CLI 未配置，点击前往设置或手工工坊"));
        var names = SpeakerLabels.Names(s);
        var builtIn = viewingVer?.TemplateId is { Length: > 0 } vtid
            ? NoteTemplates.BuiltIn.Any(t => t.Id == vtid)
            : model.TemplateFor(s).BuiltIn;
        var key = string.Join("|", s.Id, L.Language, model.Settings.AiMode, model.Ai.HasKey, model.Ai.Describe, model.CliBridgeReady, model.Settings.CliNotesPreset, glossaryRevision, builtIn,
            viewingVer?.Id ?? "", isPreview, s.UserNotes?.Count ?? 0,
            string.Join(",", names.OrderBy(n => n.Key).Select(n => $"{n.Key}={n.Value}")),
            displayedNotes is { IsEmpty: false } ? System.Text.Json.JsonSerializer.Serialize(displayedNotes) : "");
        if (key == notesKey && NotesHost.Content != null) { FinishDetail(chooseTab, preferNotes, preferMemos); return; }
        notesKey = key;
        var emptyNotesHint = model.Settings.AiMode == AiEngineMode.CloudApi
            ? (model.Ai.HasKey
                ? $"这场会议还没有纪要。点右上角「生成纪要」将调用在线云端 API（{model.Ai.Describe}）总结，或点「手工工坊」手动回填。"
                : "当前为「在线云端 API」模式，尚未填写 API Key。请前往「设置 › AI 引擎」配置，或点「手工工坊」手动整理。")
            : (model.CliBridgeReady
                ? $"这场会议还没有纪要。点右上角「生成纪要」将自动调用本地 CLI（{CliBridge.FindPreset(model.Settings.CliNotesPreset).Name}）总结，或点「手工工坊」手动回填。"
                : "这场会议还没有纪要。可在「设置 › AI 引擎」选择本机 CLI 或在线云端 API，也可以直接点「手工工坊」手动整理。");
        NotesHost.Content = displayedNotes is { IsEmpty: false } n
            ? NotesRenderer.Build(n, s.StartedAt, 14, cards: true, names: names, localizeHeadings: builtIn,
                termCard: isPreview ? null : BuildTermCard,
                onUserNoteClick: number => JumpToUserNote(id, viewingVer?.Id, number), onTimeClick: JumpToAudioAt)
            : new Border
                {
                    Style = (Style)FindResource("Panel"),
                    Child = new TextBlock
                    {
                        Style = (Style)FindResource("Helper"), FontSize = 13, Margin = new Thickness(0), TextWrapping = TextWrapping.Wrap,
                        Text = emptyNotesHint,
                    },
                };
        FinishDetail(chooseTab, preferNotes, preferMemos);
    }

    private void SyncVisibleTranscript()
    {
        if (pendingTranscript is not { } snapshot) return;
        pendingTranscript = null;
        LineVM.Sync(lines, snapshot);
    }

    // Progress may arrive many times per chunk. Never touch the store, transcript or notes cards here.
    private void RefreshNotesControls()
    {
        if (shownSession is not { } session || selected != session.Id) return;
        var run = model.NotesRunFor(session.Id);
        var busy = run != null || model.Notes.GeneratingId == session.Id;
        var hasAnyNotes = session.Notes is { IsEmpty: false } || currentVersionState.Versions.Count > 0;
        NotesBtn.IsEnabled = WorkshopBtn.IsEnabled = !busy && selected != model.LiveSessionId;
        AdoptVersionBtn.IsEnabled = !busy;
        NotesBtn.Content = L.T(run?.IsCancelling == true ? "正在取消…" : busy ? "生成中…"
            : hasAnyNotes ? "生成新版本" : "生成纪要");
        UpdateCliProgressBanner(run != null);
        NotesHost.Visibility = run != null && !hasAnyNotes ? Visibility.Collapsed : Visibility.Visible;
        if (busy) notesOutcomes.Remove(session.Id);
        var outcome = notesOutcomes.GetValueOrDefault(session.Id);
        var suppressSuccessBanner = outcome is { Saved: true } && HasActive1ABanner(session.Id);
        CliDoneBanner.Visibility = outcome == null || suppressSuccessBanner ? Visibility.Collapsed : Visibility.Visible;
        if (outcome == null || suppressSuccessBanner) return;
        CliDoneText.Text = outcome.Failed ? L.F("纪要生成失败：{0}", outcome.Message) : L.T(outcome.Message);
        CliDoneText.Foreground = outcome.Saved ? Theme.OnAir : outcome.Failed ? (Brush)FindResource("Warn") : Theme.Grey;
    }

    private void FinishDetail(bool chooseTab, bool preferNotes, bool preferMemos = false)
    {
        if (chooseTab)
        {
            if (preferNotes) TabNotes.IsChecked = true;
            else if (preferMemos) TabMemos.IsChecked = true;
            else TabLines.IsChecked = true;
        }
        QueueSearch();
    }

    private SpeakersWindow? speakersWindow;

    private void RenderSpeakers(Session session)
    {
        var groups = SpeakerLabels.Groups(session);
        SpeakersPanel.Visibility = groups.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        UiText.Set(SpeakersPreview, "Text", () => string.Join("、", groups.Take(3)
            .Select(g => g.IsNamed ? g.DisplayName : L.F("发言人 {0}", g.ColorNumber)))
            + (groups.Count > 3 ? $" 等" : ""));
        UiText.Set(SpeakersCount, "Text", () => $"({groups.Count}人)");
    }

    private void Speakers_Click(object sender, RoutedEventArgs e)
    {
        if (selected == null) return;
        if (speakersWindow is { IsVisible: true } open && open.SessionId == selected)
        {
            open.Activate();
            return;
        }
        speakersWindow?.Close();
        speakersWindow = new SpeakersWindow(model, selected) { Owner = this };
        speakersWindow.Show();
    }

    public void ShowTab(bool notes)
    {
        TabNotes.IsChecked = notes;
        TabLines.IsChecked = !notes;
    }

    private void Tab_Checked(object sender, RoutedEventArgs e)
    {
        if (NotesPane == null || AudioPane == null || MemosScroll == null) return;
        var notes = TabNotes.IsChecked == true;
        var linesOn = TabLines.IsChecked == true;
        var memosOn = TabMemos.IsChecked == true;
        var audio = TabAudio.IsChecked == true;
        NotesPane.Visibility = notes ? Visibility.Visible : Visibility.Collapsed;
        LinesScroll.Visibility = linesOn ? Visibility.Visible : Visibility.Collapsed;
        MemosScroll.Visibility = memosOn ? Visibility.Visible : Visibility.Collapsed;
        AudioPane.Visibility = audio ? Visibility.Visible : Visibility.Collapsed;
        UpdateTabThumb(animate: IsLoaded);
        if (linesOn) SyncVisibleTranscript();
        if (audio && selected != null && model.Store.Snapshot(selected) is { } snap)
            RefreshAudioPane(snap, sessionSwitched: false);
        if (IsLoaded)
        {
            if (notes) Motion.Reveal(NotesHost, offsetY: 5, ms: 170);
            else if (linesOn) Motion.FadeIn(LinesScroll, ms: 140);
            else if (memosOn) Motion.FadeIn(MemosScroll, ms: 140);
            else Motion.FadeIn(AudioPane, ms: 140);
        }
    }

    private void Search_Changed(object sender, TextChangedEventArgs e)
    {
        var hasText = SearchBox.Text.Length > 0;
        if (SearchHint != null) SearchHint.Visibility = hasText ? Visibility.Collapsed : Visibility.Visible;
        if (ClearSearchBtn != null) ClearSearchBtn.Visibility = hasText ? Visibility.Visible : Visibility.Collapsed;
        if (refreshingList) return;
        librarySearch?.Cancel();
        searchRevision++;
        SearchNavigation.Visibility = Visibility.Collapsed;
        searchTimer.Stop();
        if (SearchBox.Text.Trim().Length == 0) RefreshList();
        else searchTimer.Start();
    }

    private void QueueSearch()
    {
        var revision = ++searchRevision;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
        {
            if (revision != searchRevision) return;
            var query = SearchBox.Text.Trim();
            var relocate = query != appliedQuery || selected != appliedSession;
            var previousIndex = searchIndex;
            if (query.Length == 0)
            {
                ClearHighlights();
                searchMatches.Clear();
                searchIndex = -1;
                appliedQuery = query;
                appliedSession = selected;
                SearchNavigation.Visibility = Visibility.Collapsed;
                return;
            }
            searchMatches.Clear();
            searchIndex = -1;
            foreach (var box in SelectableText.Descendants(NotesHost))
                foreach (var range in box.Highlight(query)) searchMatches.Add(new SearchMatch(box, range));
            // The transcript is searched in its lines' text, not in boxes: most of them aren't made.
            for (var i = 0; i < lines.Count; i++)
            {
                AddHits(i, lines[i].Src, false);
                if (lines[i].DstVisibility == Visibility.Visible) AddHits(i, lines[i].Dst ?? "", true);
            }
            void AddHits(int line, string text, bool dst)
            {
                var n = 0;
                for (var at = text.IndexOf(query, StringComparison.OrdinalIgnoreCase); at >= 0; at = text.IndexOf(query, at + query.Length, StringComparison.OrdinalIgnoreCase))
                    searchMatches.Add(new SearchMatch(null, null, line, dst, n++));
            }
            highlighted = query;
            foreach (var box in SelectableText.Descendants(LinesList)) box.Highlight(query);
            appliedQuery = query;
            appliedSession = selected;
            SearchNavigation.Visibility = Visibility.Visible;
            if (searchMatches.Count > 0 && relocate) MoveSearch(1);
            else
            {
                searchIndex = searchMatches.Count == 0 ? -1 : Math.Clamp(previousIndex, 0, searchMatches.Count - 1);
                SearchCount.Text = searchMatches.Count == 0 ? "0 / 0" : $"{searchIndex + 1} / {searchMatches.Count}";
            }
        }));
    }

    private void MoveSearch(int direction)
    {
        if (searchMatches.Count == 0) return;
        searchIndex = (searchIndex + direction + searchMatches.Count) % searchMatches.Count;
        var match = searchMatches[searchIndex];
        ShowTab(match.Notes);
        UpdateLayout();
        var (box, range) = match.Notes ? (match.Box, match.Range) : LineHit(match);
        if (box != null)
        {
            var rect = range?.Start.GetCharacterRect(System.Windows.Documents.LogicalDirection.Forward) ?? Rect.Empty;
            if (rect.IsEmpty) box.BringIntoView();
            else box.BringIntoView(rect);
        }
        SearchCount.Text = $"{searchIndex + 1} / {searchMatches.Count}";
    }

    /// A transcript hit's box and range: its line is brought into view first, which makes it.
    private (SelectableText? Box, System.Windows.Documents.TextRange? Range) LineHit(SearchMatch match)
    {
        if (match.Line < 0 || match.Line >= lines.Count) return (null, null);
        if (FindChild<VirtualizingStackPanel>(LinesList) is { } panel) panel.BringIndexIntoViewPublic(match.Line);
        LinesList.UpdateLayout();
        if (LinesList.ItemContainerGenerator.ContainerFromIndex(match.Line) is not DependencyObject item) return (null, null);
        var boxes = SelectableText.Descendants(item).ToList();
        var box = match.InDst ? boxes.ElementAtOrDefault(1) : boxes.FirstOrDefault();
        var ranges = box?.Highlight(highlighted);
        return (box, ranges?.ElementAtOrDefault(match.Nth));
    }

    private static T? FindChild<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if (child is T found) return found;
            if (FindChild<T>(child) is { } deeper) return deeper;
        }
        return null;
    }

    /// A transcript line coming into view takes the search's highlight.
    private void LineBox_Loaded(object sender, RoutedEventArgs e)
    {
        if (highlighted.Length > 0 && sender is SelectableText box) box.Highlight(highlighted);
    }

    private void ClearHighlights()
    {
        highlighted = "";
        foreach (var box in searchMatches.Where(m => m.Box != null).Select(m => m.Box!).Distinct()) box.Highlight("");
        foreach (var box in SelectableText.Descendants(LinesList)) box.Highlight("");
    }

    private void PreviousMatch_Click(object sender, RoutedEventArgs e) => UiWatch.Time("search move", () => MoveSearch(-1));
    private void NextMatch_Click(object sender, RoutedEventArgs e) => UiWatch.Time("search move", () => MoveSearch(1));

    private void Search_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && SearchBox.Text.Length > 0)
        {
            SearchBox.Text = "";
            e.Handled = true;
            return;
        }
        if (e.Key != Key.Enter) return;
        if (searchTimer.IsEnabled)
        {
            searchTimer.Stop();
            RefreshList();
            e.Handled = true;
            return;
        }
        if (librarySearch != null) { e.Handled = true; return; }
        MoveSearch(Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? -1 : 1);
        e.Handled = true;
    }

    private async void Listen_Click(object sender, RoutedEventArgs e)
    {
        await ((App)Application.Current).ToggleListening();
        Refresh();
    }

    private bool fillingTemplates;

    /// The meeting's template: its own pick, else the default (marked so).
    private void RenderTemplateBox(Session s)
    {
        if (TemplateBox.IsDropDownOpen) return;
        fillingTemplates = true;
        TemplateBox.Items.Clear();
        var chosen = model.TemplateFor(s).Id;
        foreach (var t in model.Templates)
        {
            var item = UiText.Bind(new ComboBoxItem
            {
                Content = t.Id == model.Settings.DefaultTemplateId ? L.F("{0}（默认）", t.BuiltIn ? L.T(t.Name) : t.Name) : t.BuiltIn ? L.T(t.Name) : t.Name, Tag = t.Id, ToolTip = t.BuiltIn ? L.T(t.Description) : t.Description,
            }, ("Content", () => t.Id == model.Settings.DefaultTemplateId ? L.F("{0}（默认）", t.BuiltIn ? L.T(t.Name) : t.Name) : t.BuiltIn ? L.T(t.Name) : t.Name));
            TemplateBox.Items.Add(item);
            if (t.Id == chosen) TemplateBox.SelectedItem = item;
        }
        fillingTemplates = false;
    }

    /// Saves the chosen template for this meeting without auto-triggering cloud API calls.
    private void Template_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (fillingTemplates || selected == null || TemplateBox.SelectedItem is not ComboBoxItem { Tag: string tid }) return;
        var s = model.Store.Get(selected);
        if (s == null || model.TemplateFor(s).Id == tid) return;
        model.Store.SetTemplate(selected, tid == model.Settings.DefaultTemplateId ? null : tid);
        CheckSameTemplateHistoryHint(selected, tid);
    }

    private void Glossary_Click(object sender, RoutedEventArgs e) => ((App)Application.Current).OpenGlossary();

    /// Way B: Interactive AI-extracted term card that expands IN PLACE for editing & glossary save (NO modal!).
    /// Wrapped in ContentControl so SelectableText.MakeSelectable leaves interactive inputs intact.
    private UIElement BuildTermCard(NoteTerm t)
    {
        var host = new ContentControl { Margin = new Thickness(0, 0, 8, 8) };
        host.Content = BuildTermDisplayView(t, host);
        return host;
    }

    private UIElement BuildTermDisplayView(NoteTerm t, ContentControl host)
    {
        var known = model.Glossary.FindByText(t.Name);
        var inGlossary = known != null && (t.Heard.Count == 0 || model.Glossary.Knows(t.Name, t.Heard));

        var stack = new StackPanel();

        // Top row: Bold Name + optional Category badge + Note + compact ✎ edit button
        var top = new DockPanel();
        var editBtn = new Button
        {
            Content = "✎",
            Style = (Style)FindResource("GhostBtn"),
            FontSize = 11.5,
            Foreground = Theme.Grey2,
            Padding = new Thickness(6, 1, 6, 1),
            Margin = new Thickness(8, -2, -4, 0),
            VerticalAlignment = VerticalAlignment.Top,
            ToolTip = "就地修改并入库",
        };
        DockPanel.SetDock(editBtn, Dock.Right);
        editBtn.Click += (_, _) => host.Content = BuildTermInlineEditor(t, host);
        top.Children.Add(editBtn);

        var nameRow = new WrapPanel { VerticalAlignment = VerticalAlignment.Center, MaxWidth = 310 };
        nameRow.Children.Add(new TextBlock { Text = t.Name, FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = Theme.Ink, VerticalAlignment = VerticalAlignment.Center });
        if (known != null && known.Group.Length > 0)
        {
            nameRow.Children.Add(new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(0x1A, 0x00, 0x7A, 0xFF)),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(6, 1, 6, 1),
                Margin = new Thickness(6, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock { Text = known.Group, FontSize = 10, FontWeight = FontWeights.SemiBold, Foreground = Theme.Primary },
            });
        }
        if (t.Note.Length > 0)
            nameRow.Children.Add(new TextBlock { Text = t.Note, FontSize = 12, Foreground = Theme.Grey, Margin = new Thickness(6, 1, 0, 0), TextWrapping = TextWrapping.Wrap, MaxWidth = 280 });
        top.Children.Add(nameRow);
        stack.Children.Add(top);

        if (t.Heard.Count > 0)
            stack.Children.Add(new TextBlock
            {
                Text = L.T("识别成 ") + string.Join("、", t.Heard),
                FontSize = 11, Foreground = Theme.Grey2, Margin = new Thickness(0, 3, 0, 0), TextWrapping = TextWrapping.Wrap, MaxWidth = 340,
            });

        if (inGlossary)
        {
            stack.Children.Add(new TextBlock { Text = L.T("✓ 已在词库"), FontSize = 11, Foreground = Theme.OnAir, Margin = new Thickness(0, 4, 0, 0) });
        }
        else
        {
            var addBtn = new Button
            {
                Content = L.T("＋ 加入词库"),
                Style = (Style)FindResource("GhostBtn"),
                FontSize = 11,
                Foreground = Theme.Primary,
                Padding = new Thickness(0, 2, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(-2, 2, 0, 0),
                ToolTip = t.Heard.Count > 0
                    ? L.F("以后识别成「{0}」时自动改成「{1}」", string.Join("、", t.Heard), t.Name)
                    : $"将「{t.Name}」直接加入词库",
            };
            addBtn.Click += (_, _) =>
            {
                model.Glossary.Learn(t.Name, t.Heard, t.Note, known?.Group ?? "");
                var fixedCount = 0;
                if (selected is { } sid)
                    foreach (var h in t.Heard)
                        fixedCount += model.CorrectMeeting(sid, h, t.Name, includeNotes: true);
                ShowGlassToast(fixedCount > 0
                    ? $"「{t.Name}」已加入词库，并同步修正本场 {fixedCount} 处"
                    : L.F("「{0}」已加入词库", t.Name));
            };
            stack.Children.Add(addBtn);
        }

        return new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0x12, 0x16, 0x28, 0x4C)),
            BorderBrush = Theme.GlassRim,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(12, 8, 12, 8),
            MinWidth = 220,
            Child = stack,
        };
    }

    private UIElement BuildTermInlineEditor(NoteTerm t, ContentControl host)
    {
        var known = model.Glossary.FindByText(t.Name);
        var originalName = t.Name;
        var initialHeard = t.Heard.Concat(known?.Misheard ?? []).Distinct().ToList();

        var nameBox = new TextBox { Text = t.Name, Style = (Style)FindResource("Field"), Width = 126, Padding = new Thickness(8, 4, 8, 4), FontSize = 12.5, Tag = "正确写法" };
        var noteBox = new TextBox { Text = t.Note.Length > 0 ? t.Note : (known?.Note ?? ""), Style = (Style)FindResource("Field"), Width = 180, Padding = new Thickness(8, 4, 8, 4), FontSize = 12.5, Tag = "说明（选填）" };
        var catBox = new ComboBox { IsEditable = true, Width = 112, FontSize = 12, Text = known?.Group ?? "", ToolTip = "留空为通用词条，或输入新分类" };
        foreach (var g in model.Glossary.Groups) catBox.Items.Add(g);

        var heardBox = new TextBox
        {
            Text = string.Join("，", initialHeard),
            Style = (Style)FindResource("Field"),
            Width = 260,
            Padding = new Thickness(8, 4, 8, 4),
            FontSize = 12.5,
            Tag = "误识词，多个用逗号分隔",
        };
        var autoAddedOld = false;
        nameBox.LostFocus += (_, _) =>
        {
            var cur = nameBox.Text.Trim();
            if (!autoAddedOld && cur.Length > 0 && cur != originalName && originalName.Length > 0)
            {
                var list = GlossaryTerm.ParseList(heardBox.Text);
                if (!list.Contains(originalName))
                {
                    list.Add(originalName);
                    heardBox.Text = string.Join("，", list);
                }
                autoAddedOld = true;
            }
        };

        var syncChk = new CheckBox { Content = "同步修正本场", IsChecked = true, FontSize = 11.5, Foreground = Theme.Grey, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 8, 0) };
        var cancelBtn = new Button { Content = "取消", Style = (Style)FindResource("Btn"), FontSize = 11.5, Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(0, 0, 6, 0) };
        var saveBtn = new Button { Content = "保存入库", Style = (Style)FindResource("PrimaryBtn"), FontSize = 11.5, Padding = new Thickness(12, 4, 12, 4) };

        cancelBtn.Click += (_, _) => host.Content = BuildTermDisplayView(t, host);
        saveBtn.Click += (_, _) =>
        {
            var newName = nameBox.Text.Trim();
            if (newName.Length == 0) { nameBox.Focus(); return; }
            var newNote = noteBox.Text.Trim();
            var newGroup = (catBox.Text ?? "").Trim();
            var newHeard = GlossaryTerm.ParseList(heardBox.Text);
            if (newName != originalName && originalName.Length > 0 && !newHeard.Contains(originalName))
                newHeard.Add(originalName);
            newHeard = newHeard.Where(h => h != newName).Distinct().ToList();

            model.Glossary.Learn(newName, newHeard, newNote, newGroup);
            var replaced = 0;
            if (selected is { } sid)
                replaced = model.UpdateMeetingTerm(sid, originalName, newName, newNote, newHeard, syncChk.IsChecked == true);
            notesKey = "";
            RefreshSelectedDetails();
            var catHint = newGroup.Length > 0 ? $"（分类：{newGroup}）" : "";
            ShowGlassToast(replaced > 0
                ? $"「{newName}」已保存入库{catHint}，并修正本场 {replaced} 处"
                : $"「{newName}」已保存入库{catHint}");
        };

        static TextBlock Lbl(string text, double left = 0) => new()
        {
            Text = text, FontSize = 11.5, Foreground = Theme.Grey2, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(left, 0, 5, 0),
        };

        var row1 = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
        row1.Children.Add(Lbl("正确写法"));
        row1.Children.Add(nameBox);
        row1.Children.Add(Lbl("说明", 10));
        row1.Children.Add(noteBox);
        row1.Children.Add(Lbl("分类", 10));
        row1.Children.Add(catBox);

        var row2 = new WrapPanel { Margin = new Thickness(0, 8, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        row2.Children.Add(Lbl("误识词"));
        row2.Children.Add(heardBox);
        row2.Children.Add(syncChk);
        row2.Children.Add(cancelBtn);
        row2.Children.Add(saveBtn);

        var body = new StackPanel();
        body.Children.Add(row1);
        body.Children.Add(row2);

        var card = new Border
        {
            Background = Brushes.White,
            BorderBrush = Theme.Primary,
            BorderThickness = new Thickness(1.4),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(12, 10, 12, 10),
            Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 16, ShadowDepth = 2, Direction = 270, Opacity = 0.10, Color = Color.FromRgb(0x00, 0x51, 0xD5) },
            Child = body,
        };
        card.Loaded += (_, _) => { nameBox.Focus(); nameBox.SelectAll(); };
        return card;
    }

    /// Way A: Right-click on a transcript line opens the in-place correction strip directly below that line (NO modal!).
    private void Src_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (sender is not SelectableText box) return;
        var vm = box.DataContext as LineVM;
        var picked = box.Selection.Text.Trim();
        var menu = new ContextMenu();
        menu.Items.Add(new MenuItem { Header = L.T("复制"), Command = ApplicationCommands.Copy, CommandTarget = box });
        var usable = picked.Length is > 0 and <= 30 && !picked.Contains('\n');
        var fix = new MenuItem
        {
            Header = usable ? L.F("原地改正「{0}」并加入词库", picked) : "原地纠偏这一句并加入词库",
            IsEnabled = vm != null,
        };
        fix.Click += (_, _) => { if (vm != null) OpenLineInlineEdit(vm, usable ? picked : ""); };
        menu.Items.Add(fix);
        box.ContextMenu = menu;
    }

    private void LineInlineEdit_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: LineVM vm })
            OpenLineInlineEdit(vm, "");
    }

    private void OpenLineInlineEdit(LineVM target, string prefillHeard)
    {
        foreach (var l in lines)
            if (!ReferenceEquals(l, target) && l.IsEditing) l.IsEditing = false;

        if (target.IsEditing && string.IsNullOrEmpty(prefillHeard))
        {
            target.IsEditing = false;
            return;
        }

        target.EditHeard = prefillHeard;
        target.EditRight = prefillHeard;
        var known = prefillHeard.Length > 0 ? model.Glossary.FindByText(prefillHeard) : null;
        target.EditGroup = known?.Group ?? "";
        target.EditReplaceAll = true;
        var count = prefillHeard.Length > 0 && selected is { } id && model.Store.Get(id) is { } s
            ? s.Lines.Sum(l => Glossary.CountOf(l.Src, prefillHeard))
            : 0;
        target.EditMatchHint = count > 0
            ? $"同步替换本场逐字稿与纪要中的 {count} 处旧写法"
            : "同步替换本场逐字稿与纪要中的旧写法";
        target.IsEditing = true;
    }

    private void InlineCategoryCombo_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not ComboBox combo) return;
        var current = combo.Text;
        combo.Items.Clear();
        foreach (var g in model.Glossary.Groups) combo.Items.Add(g);
        combo.Text = current;
    }

    private void LineInlineCancel_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: LineVM vm })
            vm.IsEditing = false;
    }

    private void LineInlineSave_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: LineVM vm } || selected is not { } id) return;
        var heard = (vm.EditHeard ?? "").Trim();
        var right = (vm.EditRight ?? "").Trim();
        var group = (vm.EditGroup ?? "").Trim();
        if (right.Length == 0)
        {
            ShowGlassToast("请先填写正确写法");
            return;
        }

        if (heard.Length == 0 || heard == right)
        {
            model.Glossary.Learn(right, [], group: group);
            vm.IsEditing = false;
            ShowGlassToast(group.Length > 0 ? $"「{right}」已加入词库（分类：{group}）" : $"「{right}」已加入词库");
            return;
        }

        model.Glossary.Learn(right, [heard], group: group);
        var changed = vm.EditReplaceAll ? model.CorrectMeeting(id, heard, right, includeNotes: true) : 0;
        vm.IsEditing = false;
        notesKey = "";
        RefreshSelectedDetails();
        var catHint = group.Length > 0 ? $"（分类：{group}）" : "";
        ShowGlassToast(changed > 0
            ? $"「{right}」已入库{catHint}，同步改正本场 {changed} 处"
            : $"「{right}」已入库{catHint}");
    }

    private void Templates_Click(object sender, RoutedEventArgs e) =>
        ((App)Application.Current).OpenTemplates(selected is { } id ? model.TemplateFor(model.Store.Get(id)).Id : null);

    private async void Generate_Click(object sender, RoutedEventArgs e)
    {
        if (selected == null || model.NotesRunFor(selected) != null || model.Notes.GeneratingId == selected) return;
        var id = selected;
        var isCloud = model.Settings.AiMode == AiEngineMode.CloudApi;

        if (isCloud)
        {
            if (!model.Ai.HasKey)
            {
                if (Dialog.Confirm(this, "尚未配置在线云端 API",
                        "当前已选「在线云端 API」模式，但还没有填写 API Key。\n\n是否前往「设置 › AI 引擎」填写？（也可以直接用「手工工坊」）",
                        "前往设置"))
                    ((App)Application.Current).OpenSettings(aiEngineTab: true);
                return;
            }
        }
        else if (!model.CliBridgeReady)
        {
            if (Dialog.Confirm(this, "尚未检测到可用本地 CLI",
                    "当前为「本地 CLI 桥接」模式，但尚未检测到已安装的 CLI 工具。\n\n你可以前往「设置 › AI 引擎」切换在线云端 API，或先用「手工工坊」。",
                    "前往设置"))
                ((App)Application.Current).OpenSettings(aiEngineTab: true);
            return;
        }

        TabNotes.IsChecked = true;
        var attempt = new object();
        manualAttempts[id] = attempt;
        notesOutcomes.Remove(id);
        NotesOutcome outcome;
        NotesImportResult? genResult = null;
        try
        {
            genResult = isCloud ? await model.GenerateNotesViaCloudAsync(id) : await model.GenerateNotesViaCliAsync(id);
            if (genResult.Success) OnGeneratedVersionResult(id, genResult);
            outcome = genResult.Success
                ? new(true, !genResult.IsAdopted && genResult.VersionSeq > 0 ? $"已生成新版本 v{genResult.VersionSeq}（原采用版已保留）" : "纪要已保存")
                : new(false, genResult.Message, Failed: true);
        }
        catch (OperationCanceledException)
        {
            outcome = new(false, "已取消本次纪要整理。");
        }
        if (manualAttempts.GetValueOrDefault(id) != attempt) return;
        manualAttempts.Remove(id);
        if (model.NotesRunFor(id) != null) return;
        notesOutcomes[id] = outcome;
        if (selected == id)
        {
            if (genResult?.Success == true)
            {
                notesKey = "";
                versionBarSignature = null;
                activeBannerSignature = null;
                ShowDetail(id, keepTab: true);
            }
            else
            {
                RefreshNotesControls();
            }
        }
        // Store.Changed already queued the saved notes. Don't redraw the tree or transcript again here.
    }

    private readonly Dictionary<string, object> manualAttempts = [];

    private void CliCancel_Click(object sender, RoutedEventArgs e)
    {
        if (selected != null) model.CancelNotes(selected);
    }

    private void UpdateCliProgressBanner(bool busy)
    {
        if (CliProgressBanner == null) return;
        if (busy)
        {
            CliProgressBanner.Visibility = Visibility.Visible;
            UpdateCliProgressClock();
            if (!cliTickTimer.IsEnabled) cliTickTimer.Start();
            StartCliMotion();
        }
        else
        {
            CliProgressBanner.Visibility = Visibility.Collapsed;
            cliTickTimer.Stop();
            StopCliMotion();
        }
    }

    private void UpdateCliProgressClock()
    {
        if (selected == null || model.NotesRunFor(selected) is not { } run) return;
        CliCancelBtn.IsEnabled = !run.IsCancelling;
        CliStatusText.Text = run.Status;
        var elapsed = DateTime.UtcNow - run.StartedAt;
        if (elapsed < TimeSpan.Zero) elapsed = TimeSpan.Zero;
        CliElapsedText.Text = $"{(int)elapsed.TotalMinutes:00}:{elapsed.Seconds:00}";
    }

    private void StartCliMotion()
    {
        if (cliAnimRunning || !Motion.Enabled) return;
        cliAnimRunning = true;
        var pulse = new DoubleAnimation(1.0, 0.25, TimeSpan.FromMilliseconds(720))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
        };
        CliPulseDot.BeginAnimation(OpacityProperty, pulse);

        var width = Math.Max(420, NotesPane.ActualWidth > 0 ? NotesPane.ActualWidth : 760);
        var sweep = new DoubleAnimation(-130, width + 40, TimeSpan.FromMilliseconds(1350))
        {
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut },
        };
        CliSweepTransform.BeginAnimation(TranslateTransform.XProperty, sweep);
    }

    private void StopCliMotion()
    {
        if (!cliAnimRunning) return;
        cliAnimRunning = false;
        CliPulseDot.BeginAnimation(OpacityProperty, null);
        CliPulseDot.Opacity = 1;
        CliSweepTransform.BeginAnimation(TranslateTransform.XProperty, null);
        CliSweepTransform.X = -130;
    }

    private void Workshop_Click(object sender, RoutedEventArgs e)
    {
        if (selected != null) OpenWorkshop(selected);
    }

    private void OpenWorkshop(string id)
    {
        var result = NotesWorkshopWindow.ShowForResult(this, model, id);
        if (result?.Success == true)
        {
            OnGeneratedVersionResult(id, result);
            notesOutcomes.Remove(id);
            notesKey = "";
            versionBarSignature = null;
            activeBannerSignature = null;
            RefreshList();
            ShowDetail(id, keepTab: true);
            TabNotes.IsChecked = true;
            if (!result.IsAdopted && result.VersionSeq > 0)
                ShowGlassToast($"手工工坊已存为新版本 v{result.VersionSeq}（原采用版已保留）");
        }
    }

    private void Export_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button button) OpenExportMenu(button);
    }

    private void OpenExportMenu(Button button)
    {
        if (selected == null) return;
        var state = LoadVersionState(selected);
        var (viewing, active, isPreview) = ResolveDisplayedVersion(selected, state);
        var hasNotes = (viewing?.Notes ?? model.Store.Get(selected)?.Notes) is { IsEmpty: false };
        var menu = new ContextMenu { PlacementTarget = button, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };

        MenuItem SectionHeader(string text) => new()
        {
            Header = text,
            IsEnabled = false,
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Foreground = Theme.Grey,
        };

        if (isPreview && viewing != null && active != null)
        {
            var warnBanner = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(0x22, 0xFF, 0x95, 0x00)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(0x48, 0xFF, 0x95, 0x00)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(9, 5, 9, 5),
                Margin = new Thickness(2, 2, 2, 4),
                Child = new TextBlock
                {
                    Text = $"⚠ 将导出当前预览的 v{viewing.Seq}（非当前采用版 v{active.Seq}）",
                    FontSize = 11,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = new SolidColorBrush(Color.FromRgb(0xA8, 0x5B, 0x00)),
                    TextWrapping = TextWrapping.Wrap,
                    MaxWidth = 240,
                },
            };
            menu.Items.Add(warnBanner);
        }
        else if (state.Versions.Count >= 2 && active != null)
        {
            menu.Items.Add(SectionHeader($"导出当前采用版：{active.DisplayTitle(shortName: true)}"));
        }

        menu.Items.Add(SectionHeader("AI 会议纪要（不含逐字稿）"));
        var formalWord = new MenuItem { Header = "正式会议纪要（Word 表格版 .docx）" };
        formalWord.Click += (_, _) => ExportFormalMinutes(".docx");
        menu.Items.Add(formalWord);

        var notesMd = new MenuItem { Header = "仅会议纪要（Markdown .md）" };
        notesMd.Click += (_, _) => ExportFormalMinutes(".md");
        menu.Items.Add(notesMd);

        var notesTxt = new MenuItem { Header = "仅会议纪要（纯文本 .txt）" };
        notesTxt.Click += (_, _) => ExportFormalMinutes(".txt");
        menu.Items.Add(notesTxt);

        if (!hasNotes)
        {
            formalWord.ToolTip = notesMd.ToolTip = notesTxt.ToolTip = "当前会议尚未生成 AI 纪要，请先点「生成纪要」";
        }

        menu.Items.Add(new Separator());
        menu.Items.Add(SectionHeader("纪要 + 完整逐字稿（存档版）"));
        foreach (var (label, extension) in new[]
        {
            ("纪要 + 逐字稿（Word .docx）", ".docx"),
            ("纪要 + 逐字稿（Markdown .md）", ".md"),
            ("纪要 + 逐字稿（纯文本 .txt）", ".txt"),
        })
        {
            var item = new MenuItem { Header = label };
            item.Click += (_, _) => ExportFullArchive(extension);
            menu.Items.Add(item);
        }
        button.ContextMenu = menu;
        menu.IsOpen = true;
    }

    private void ExportFormalMinutes(string extension)
    {
        if (selected == null || BuildExportSnapshot(selected, out var viewing, out _, out var isPreview) is not { } s) return;
        if (s.Notes is null or { IsEmpty: true })
        {
            Dialog.Confirm(this, "还没有会议纪要", "这场会议目前只有逐字稿，还没有 AI 总结的纪要。请先点右上角「生成纪要」，或改用「纪要 + 完整逐字稿」导出。", "知道了");
            return;
        }

        var meta = FormalMinutesMeta.FromSession(s);
        var baseName = model.Store.Get(selected)?.DisplayTitle ?? s.DisplayTitle;
        var suffix = isPreview && viewing != null ? $"_v{viewing.Seq}" : "";
        var fileStem = (baseName.Contains("纪要", StringComparison.Ordinal) ? baseName : baseName + "_会议纪要") + suffix;
        WriteExportFile(fileStem, extension, tempPath =>
        {
            if (extension == ".docx") File.WriteAllBytes(tempPath, WordExport.CreateFormalMinutes(s, meta));
            else if (extension == ".md") File.WriteAllText(tempPath, TranscriptExport.NotesOnlyMarkdown(s, meta), new System.Text.UTF8Encoding(false));
            else File.WriteAllText(tempPath, TranscriptExport.NotesOnlyPlainText(s, meta), new System.Text.UTF8Encoding(true));
        });
    }

    private void ExportFullArchive(string extension)
    {
        if (selected == null || BuildExportSnapshot(selected, out var viewing, out _, out var isPreview) is not { } s) return;
        var baseName = model.Store.Get(selected)?.DisplayTitle ?? s.DisplayTitle;
        var suffix = isPreview && viewing != null ? $"_v{viewing.Seq}" : "";
        WriteExportFile(baseName + "_纪要与逐字稿" + suffix, extension, tempPath =>
        {
            if (extension == ".docx") File.WriteAllBytes(tempPath, WordExport.Create(s, model.Settings.IncludeTranslationInExport));
            else if (extension == ".md") File.WriteAllText(tempPath, TranscriptExport.Markdown(s, model.Settings.IncludeTranslationInExport), new System.Text.UTF8Encoding(false));
            else File.WriteAllText(tempPath, TranscriptExport.PlainText(s, model.Settings.IncludeTranslationInExport), new System.Text.UTF8Encoding(true));
        });
    }

    private void WriteExportFile(string rawStem, string extension, Action<string> writer)
    {
        var name = string.Concat(rawStem.Split(Path.GetInvalidFileNameChars())).Trim();
        if (name.Length == 0) name = "会议纪要";
        var filter = extension == ".docx" ? L.T("Word 文档 (.docx)") : extension == ".md" ? "Markdown (.md)" : L.T("文本 (.txt)");
        var dlg = new SaveFileDialog { FileName = name + extension, Filter = filter + "|*" + extension, DefaultExt = extension, AddExtension = true };
        if (!string.IsNullOrWhiteSpace(model.Settings.DefaultExportDirectory) && Directory.Exists(model.Settings.DefaultExportDirectory))
            dlg.InitialDirectory = model.Settings.DefaultExportDirectory;
        if (dlg.ShowDialog(this) != true) return;
        var temporary = dlg.FileName + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            writer(temporary);
            File.Move(temporary, dlg.FileName, overwrite: true);
            ShowGlassToast($"已导出：{Path.GetFileName(dlg.FileName)}");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Log.Debug($"export: failed {error.GetType().Name}");
            Dialog.Confirm(this, L.T("导出失败"), L.T("请检查文件是否正被占用，以及保存位置是否可写。"), L.T("确定"));
        }
        finally { if (File.Exists(temporary)) { try { File.Delete(temporary); } catch (IOException) { } catch (UnauthorizedAccessException) { } } }
    }

    private void DeleteSession(string id)
    {
        if (id == model.Store.LiveId || model.Store.Get(id) is not { } session) return;
        if (!Dialog.Confirm(this, L.F("删除「{0}」？", session.DisplayTitle), L.T("将删除本场录音、逐字稿、纪要和手记（含未保存的草稿），无法恢复。"), L.T("删除"), danger: true, defaultCancel: true)) return;
        if (loadedAudioSessionId == id) StopAndCloseAudio();
        ClearSessionVersionUiState(id);
        LibraryAction(() => model.Store.Delete(id));
        if (model.Store.Get(id) == null)
        {
            model.ForgetDeletedMeeting(id);
            if (selected == id) selected = null;
        }
        RefreshList();
    }

    private void HeaderToolbar_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (NotesTools == null) return;
        var compact = e.NewSize.Width < 870;
        Grid.SetRow(NotesTools, compact ? 1 : 0);
        Grid.SetColumn(NotesTools, compact ? 0 : 1);
        Grid.SetColumnSpan(NotesTools, compact ? 2 : 1);
        NotesTools.HorizontalAlignment = compact ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        NotesTools.Margin = compact ? new Thickness(0, 8, 0, 0) : new Thickness(0);
        if (shownSession is { } s && selected == s.Id && currentVersionState.Versions.Count > 0)
        {
            var (viewing, active, isPreview) = ResolveDisplayedVersion(s.Id, currentVersionState);
            var busy = model.NotesRunFor(s.Id) != null || model.Notes.GeneratingId == s.Id;
            RenderVersionChrome(s, currentVersionState, viewing, active, isPreview, busy);
        }
    }

    // While an async search is in flight the user can start editing the previous row.
    // Never commit its title to a different meeting when the result changes selection.
    private string? editingTitleFor;
    private void Title_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) => editingTitleFor = selected;
    private void Title_LostFocus(object sender, RoutedEventArgs e) => SaveTitle();
    private void FinishTitleEdit()
    {
        SaveTitle();
        if (TitleBox.IsKeyboardFocused) Keyboard.ClearFocus();
    }

    private void Title_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        SaveTitle();
        Keyboard.ClearFocus();
    }

    private void SaveTitle()
    {
        var id = editingTitleFor;
        editingTitleFor = null;
        if (id == null || id != selected || model.Store.Get(id) is not { } s) return;
        var t = TitleBox.Text.Trim();
        if (t.Length > 0 && t != DisplayTitle(s)) model.Store.Rename(id, t);
    }

    private static string DisplayTitle(Session session)
    {
        if ((session.Renamed ?? !session.Title.StartsWith("会议 ")) || L.Language == "zh-CN") return session.DisplayTitle;
        var date = session.StartedAt.ToLocalTime();
        var culture = System.Globalization.CultureInfo.GetCultureInfo(L.Language);
        return !string.IsNullOrEmpty(session.Notes?.Title)
            ? date.ToString("m", culture) + " " + session.Notes.Title
            : L.F("会议 {0}", date.ToString("g", culture));
    }
}
