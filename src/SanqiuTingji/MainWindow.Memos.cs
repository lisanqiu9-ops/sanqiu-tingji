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

    private void RefreshMemosPane(Session session, NotesVersionState versionState, bool sessionSwitched)
    {
        if (MemosPane == null) return;
        if (sessionSwitched)
        {
            memos.Clear();
            MemoInputBox.Text = "";
        }

        var list = session.UserNotes ?? [];
        var count = list.Count;

        if (TabMemoBadge != null && TabMemoCountText != null)
        {
            TabMemoBadge.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
            TabMemoCountText.Text = count.ToString();
        }

        var existing = memos.ToDictionary(m => m.Id, StringComparer.Ordinal);
        var desired = new List<UserNoteVM>(count);
        for (var i = 0; i < count; i++)
        {
            var note = list[i];
            if (existing.TryGetValue(note.Id, out var vm))
            {
                vm.UpdateFrom(note, i + 1, session.StartedAt);
                desired.Add(vm);
            }
            else
            {
                desired.Add(new UserNoteVM(note, i + 1, session.StartedAt));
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
        var sourceHash = SessionStore.ComputeSourceHash(session.Lines, session.UserNotes);
        var stale = active != null && active.IsTranscriptStale(sourceHash);
        var isLive = session.Id == model.LiveSessionId;
        MemoSyncBanner.Visibility = count > 0 && stale && !isLive ? Visibility.Visible : Visibility.Collapsed;

        UpdateMemoAddButtonState();
    }

    public void ShowMemosTab()
    {
        if (TabMemos != null) TabMemos.IsChecked = true;
    }

    private void JumpToUserNote(int oneBasedNumber)
    {
        if (selected == null || TabMemos == null) return;
        TabMemos.IsChecked = true;
        if (oneBasedNumber < 1 || oneBasedNumber > memos.Count) return;
        var target = memos[oneBasedNumber - 1];
        HighlightMemo(target.Id);
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (MemosList.ItemContainerGenerator.ContainerFromItem(target) is FrameworkElement el)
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

    private void MemoInputBox_TextChanged(object sender, TextChangedEventArgs e) => UpdateMemoAddButtonState();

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
        var added = model.Store.AddUserNote(id, text, atSeconds);
        if (added == null) return;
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

    private void MemoEdit_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: UserNoteVM vm }) return;
        foreach (var other in memos)
            if (other != vm && other.IsEditing) other.IsEditing = false;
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
        var next = vm.EditText.Trim();
        if (next.Length == 0)
        {
            ShowGlassToast("手记内容不能为空，如需移除请点删除");
            return;
        }
        vm.IsEditing = false;
        if (model.Store.UpdateUserNote(id, vm.Id, next))
        {
            notesKey = "";
            versionBarSignature = null;
            ShowDetail(id, keepTab: true);
            ShowGlassToast("手记已更新");
        }
    }

    private void MemoDelete_Click(object sender, RoutedEventArgs e)
    {
        if (selected is not { } id || sender is not FrameworkElement { DataContext: UserNoteVM vm }) return;
        if (model.Store.DeleteUserNote(id, vm.Id))
        {
            notesKey = "";
            versionBarSignature = null;
            ShowDetail(id, keepTab: true);
            ShowGlassToast($"已删除手记 {vm.Code}");
        }
    }
}
