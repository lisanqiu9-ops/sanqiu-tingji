using SanqiuTingji.Localization;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace SanqiuTingji.App;

public sealed class UserNoteVM : INotifyPropertyChanged
{
    public string Id { get; }
    internal string DraftSlot => "edit:" + Id;
    private int number;
    private string text;
    private string timeLabel;
    private double? seconds;
    private bool isEditing;
    private string editText = "";
    private bool isHighlighted;

    public int Number
    {
        get => number;
        set
        {
            if (number == value) return;
            number = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(Code));
        }
    }

    public string Code => $"N{Number}";
    public double? Seconds { get => seconds; set { if (seconds == value) return; seconds = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasTime)); OnPropertyChanged(nameof(TimeVisibility)); OnPropertyChanged(nameof(UntimedVisibility)); } }
    public bool HasTime => seconds.HasValue;
    public Visibility TimeVisibility => seconds.HasValue ? Visibility.Visible : Visibility.Collapsed;
    public Visibility UntimedVisibility => seconds.HasValue ? Visibility.Collapsed : Visibility.Visible;
    public string TimeLabel { get => timeLabel; set { if (timeLabel == value) return; timeLabel = value; OnPropertyChanged(); } }

    public string Text
    {
        get => text;
        set
        {
            if (text == value) return;
            text = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(QuestionVisibility));
        }
    }

    public Visibility QuestionVisibility => LooksLikeQuestion(text) ? Visibility.Visible : Visibility.Collapsed;

    public bool IsEditing
    {
        get => isEditing;
        set
        {
            if (isEditing == value) return;
            isEditing = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ViewVisibility));
            OnPropertyChanged(nameof(EditVisibility));
        }
    }

    public Visibility ViewVisibility => isEditing ? Visibility.Collapsed : Visibility.Visible;
    public Visibility EditVisibility => isEditing ? Visibility.Visible : Visibility.Collapsed;
    public string EditText { get => editText; set { if (editText == value) return; editText = value; OnPropertyChanged(); } }

    public bool IsHighlighted
    {
        get => isHighlighted;
        set
        {
            if (isHighlighted == value) return;
            isHighlighted = value;
            OnPropertyChanged();
        }
    }

    public UserNoteVM(UserNote note, int number, DateTime startedAt)
    {
        Id = note.Id;
        this.number = number;
        seconds = note.T;
        timeLabel = note.T is { } sec ? NotesPrompt.ClockAt(startedAt.ToLocalTime(), sec) : "会后补充";
        text = note.Text;
    }

    public void UpdateFrom(UserNote note, int newNumber, DateTime startedAt)
    {
        Number = newNumber;
        Seconds = note.T;
        TimeLabel = note.T is { } sec ? NotesPrompt.ClockAt(startedAt.ToLocalTime(), sec) : "会后补充";
        if (!IsEditing) Text = note.Text;
    }

    private static bool LooksLikeQuestion(string value)
    {
        var s = value.Trim();
        if (s.Length == 0) return false;
        return s.StartsWith('?') || s.StartsWith('？') || s.EndsWith('?') || s.EndsWith('？');
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new(name));
}

public partial class MainWindow
{
    private readonly ObservableCollection<UserNoteVM> memos = [];
    private DispatcherTimer? memoHighlightTimer;
    private string? highlightedMemoId;

    private void InitMemosPane()
    {
        if (MemosList != null) MemosList.ItemsSource = memos;
    }

    private void RefreshMemosPane(Session session, NotesVersionState versionState, bool sessionSwitched, NoteSourceCheck source)
    {
        if (MemosPane == null) return;
        if (sessionSwitched)
        {
            memos.Clear();
            MemoInputBox.Text = model.RejectedMemo(session.Id, AppModel.MainDraft)?.Text ?? "";
        }

        var list = session.UserNotes ?? [];
        var count = list.Count;

        if (TabMemoBadge != null && TabMemoCountText != null)
        {
            TabMemoBadge.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
            TabMemoCountText.Text = count.ToString();
        }

        var ambiguous = list.GroupBy(n => n.Id, StringComparer.Ordinal)
            .Where(g => string.IsNullOrWhiteSpace(g.Key) || g.Count() > 1).Select(g => g.Key).ToHashSet();
        var existing = memos.Where(m => !ambiguous.Contains(m.Id)).GroupBy(m => m.Id, StringComparer.Ordinal)
            .Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var desired = new List<UserNoteVM>(count);
        for (var i = 0; i < count; i++)
        {
            var note = list[i];
            if (!ambiguous.Contains(note.Id) && existing.Remove(note.Id, out var vm))
            {
                vm.UpdateFrom(note, i + 1, session.StartedAt);
                desired.Add(vm);
            }
            else
            {
                var row = new UserNoteVM(note, i + 1, session.StartedAt);
                if (!ambiguous.Contains(note.Id) && model.RejectedMemo(session.Id, row.DraftSlot) is { } failed)
                {
                    row.EditText = failed.Text;
                    row.IsEditing = true;
                }
                var id = session.Id;
                row.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName is not (nameof(row.EditText) or nameof(row.IsEditing))) return;
                    model.TrackMemoDraft(id, row.DraftSlot, row.IsEditing && row.EditText != row.Text ? row.EditText : null);
                };
                desired.Add(row);
            }
        }

        var same = memos.Count == desired.Count && !desired.Where((vm, idx) => !ReferenceEquals(memos[idx], vm)).Any();
        if (!same)
        {
            memos.Clear();
            foreach (var vm in desired) memos.Add(vm);
        }

        var timedCount = list.Count(n => n.T.HasValue);
        MemosEmptyPanel.Visibility = count == 0 ? Visibility.Visible : Visibility.Collapsed;
        MemosListCard.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (count > 0)
        {
            MemosCountSummary.Text = timedCount > 0
                ? $"共 {count} 条 · {timedCount} 条已绑定会议时刻，点击时间可跳原声"
                : $"共 {count} 条 · 生成纪要时将自动作为高优先依据融合";
        }

        // Surface gentle sync prompt when user notes changed after the active version was generated.
        var active = versionState.Active;
        var stale = active?.IsTranscriptStale(source) == true;
        var isLive = session.Id == model.LiveSessionId;
        MemoSyncBanner.Visibility = count > 0 && stale && !isLive ? Visibility.Visible : Visibility.Collapsed;

        UpdateMemoAddButtonState();
    }

    public void ShowMemosTab()
    {
        if (TabMemos != null) TabMemos.IsChecked = true;
    }

    private void JumpToUserNote(string id, string? versionId, int number)
    {
        if (selected != id || TabMemos == null) return;
        if (number == 0) { ShowMemosTab(); return; } // Overview, not a citation.
        if (model.Store.Snapshot(id) is not { } session) return;
        var versions = LoadVersionState(id);
        var source = new NoteSourceCheck(session);
        var note = versions.Find(versionId)?.ResolveUserNote(source, number);
        if (note == null)
        {
            ShowGlassToast(L.F("无法定位原手记 N{0}：手记已删除或此版本缺少来源记录。", number));
            return;
        }
        // A click can beat the throttled refresh after an edit. Reconcile by ID, not position.
        RefreshMemosPane(session, versions, false, source);
        if (memos.FirstOrDefault(m => m.Id == note.Id) is not { } target) return;
        ShowMemosTab();
        HighlightMemo(target.Id);
        if (target.Number != number) ShowGlassToast(L.F("该版本的 N{0} 现在是 N{1}。", number, target.Number));
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (selected == id && highlightedMemoId == note.Id &&
                MemosList.ItemContainerGenerator.ContainerFromItem(target) is FrameworkElement el)
                el.BringIntoView();
        }));
    }

    private void HighlightMemo(string noteId)
    {
        foreach (var vm in memos) vm.IsHighlighted = vm.Id == noteId;
        highlightedMemoId = noteId;
        memoHighlightTimer?.Stop();
        memoHighlightTimer ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.2) };
        memoHighlightTimer.Tick -= ClearMemoHighlight_Tick;
        memoHighlightTimer.Tick += ClearMemoHighlight_Tick;
        memoHighlightTimer.Start();
    }

    private void ClearMemoHighlight_Tick(object? sender, EventArgs e)
    {
        memoHighlightTimer?.Stop();
        if (highlightedMemoId == null) return;
        foreach (var vm in memos) vm.IsHighlighted = false;
        highlightedMemoId = null;
    }

    private void UpdateMemoAddButtonState()
    {
        if (MemoAddBtn == null || MemoInputBox == null || MemoInputPlaceholder == null) return;
        var raw = MemoInputBox.Text;
        MemoInputPlaceholder.Visibility = string.IsNullOrEmpty(raw) ? Visibility.Visible : Visibility.Collapsed;
        MemoAddBtn.IsEnabled = selected != null && !string.IsNullOrWhiteSpace(raw);
    }

    private void MemoInputBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        UpdateMemoAddButtonState();
        if (selected is { } id) model.TrackMemoDraft(id, AppModel.MainDraft, MemoInputBox.Text);
    }

    private void MemoInputBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift)
        {
            e.Handled = true;
            var caret = MemoInputBox.CaretIndex;
            MemoInputBox.Text = MemoInputBox.Text.Insert(caret, Environment.NewLine);
            MemoInputBox.CaretIndex = caret + Environment.NewLine.Length;
            return;
        }
        if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None)
        {
            e.Handled = true;
            CommitNewMemo();
        }
    }

    private void AddMemo_Click(object sender, RoutedEventArgs e) => CommitNewMemo();

    private void CommitNewMemo()
    {
        if (selected is not { } id) return;
        var text = MemoInputBox.Text.Trim();
        if (text.Length == 0) return;
        double? atSeconds = model.IsListening && model.LiveSessionId == id ? model.ElapsedSeconds : null;
        if (model.RejectedMemo(id, AppModel.MainDraft) is { } draft && (draft.Attempted || atSeconds == null)) atSeconds = draft.Time;
        var added = model.Store.AddUserNote(id, text, atSeconds);
        if (added == null)
        {
            model.SetRejectedMemo(id, AppModel.MainDraft, MemoInputBox.Text, atSeconds);
            ShowGlassToast(L.T("手记未保存，内容已保留。请检查磁盘空间或写入权限后重试。"));
            return;
        }
        MemoInputBox.Text = "";
        notesKey = "";
        versionBarSignature = null;
        ShowDetail(id, keepTab: true);
        HighlightMemo(added.Id);
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() => MemosScroll?.ScrollToEnd()));
    }

    private void MemoTime_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: UserNoteVM { Seconds: { } sec } }) return;
        if (selected != null && SanqiuTingji.Audio.MeetingAudioStore.FindAudioPath(model.Store, selected) != null)
        {
            JumpToAudioAt(sec);
            return;
        }
        // Fallback when no raw audio is kept: switch to transcript around that moment.
        if (selected != null && model.Store.Get(selected) is { Lines.Count: > 0 })
        {
            TabLines.IsChecked = true;
            ShowGlassToast($"本场未保存原始录音，已切至逐字稿（对应 {NotesPrompt.ClockAt(shownSession!.StartedAt.ToLocalTime(), sec)}）");
        }
        else
        {
            ShowGlassToast("本场会议没有可播放的原始录音");
        }
    }

    private bool CanChangeMemo(UserNoteVM row)
    {
        if (!string.IsNullOrWhiteSpace(row.Id) && memos.Contains(row) && memos.Count(m => m.Id == row.Id) == 1) return true;
        ShowGlassToast(L.T("无法唯一识别这条手记。请复制内容并新建手记。"));
        return false;
    }

    private void MemoEdit_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: UserNoteVM vm } || !CanChangeMemo(vm)) return;
        foreach (var other in memos)
            if (other != vm && other.IsEditing && selected is { } id && model.RejectedMemo(id, other.DraftSlot) == null)
                other.IsEditing = false;
        vm.EditText = vm.Text;
        vm.IsEditing = true;
    }

    private void MemoCancelEdit_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: UserNoteVM vm })
            vm.IsEditing = false;
    }

    private void MemoSaveEdit_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: UserNoteVM vm })
            SaveMemoEdit(vm);
    }

    private void MemoEditBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: UserNoteVM vm }) return;
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            vm.IsEditing = false;
        }
        else if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            e.Handled = true;
            SaveMemoEdit(vm);
        }
    }

    private void SaveMemoEdit(UserNoteVM vm)
    {
        if (selected is not { } id) return;
        if (!CanChangeMemo(vm)) return;
        var next = vm.EditText.Trim();
        if (next.Length == 0)
        {
            ShowGlassToast("手记内容不能为空，如需移除请点删除");
            return;
        }
        if (!model.Store.UpdateUserNote(id, vm.Id, next))
        {
            model.SetRejectedMemo(id, vm.DraftSlot, vm.EditText);
            ShowGlassToast(L.T("手记未保存，内容已保留。请检查磁盘空间或写入权限后重试。"));
            return;
        }
        vm.IsEditing = false;
        notesKey = "";
        versionBarSignature = null;
        ShowDetail(id, keepTab: true);
        ShowGlassToast(L.T("手记已更新"));
    }

    private void MemoDelete_Click(object sender, RoutedEventArgs e)
    {
        if (selected is not { } id || sender is not FrameworkElement { DataContext: UserNoteVM vm }) return;
        if (!CanChangeMemo(vm)) return;
        if (model.Store.DeleteUserNote(id, vm.Id))
        {
            model.TrackMemoDraft(id, vm.DraftSlot, null);
            notesKey = "";
            versionBarSignature = null;
            ShowDetail(id, keepTab: true);
            ShowGlassToast(L.F("已删除手记 {0}", vm.Code));
        }
        else ShowGlassToast(L.T("手记未删除，请检查磁盘空间或写入权限后重试。"));
    }
}
