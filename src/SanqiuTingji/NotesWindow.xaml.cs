using SanqiuTingji.Audio;
using SanqiuTingji.Localization;
using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace SanqiuTingji.App;

/// The floating live transcript window ("实时听记"): never steals focus from the meeting app,
/// stays hidden from screen captures when configured, and minimizes cleanly to the tray while listening continues.
public partial class NotesWindow : Window
{
    private readonly AppModel model;
    private readonly ObservableCollection<LineVM> lines = [];
    private readonly DispatcherTimer clock = new() { Interval = TimeSpan.FromSeconds(1) };
    private string? sessionId;
    private MeetingEndWatch.Pending? pending;
    private bool placed;
    private bool jotInputActive;
    private IntPtr jotPrevForeground;
    private static readonly Brush JotFrameIdleBorder = FrozenA(0x26, 0x16, 0x28, 0x4C);
    private static readonly Brush JotFrameFocusBorder = FrozenA(0xFF, 0x00, 0x7A, 0xFF);

    public NotesWindow(AppModel model)
    {
        this.model = model;
        InitializeComponent();
        LinesList.ItemsSource = lines;
        PropertyChangedEventManager.AddHandler(L.Instance, LanguageChanged, "Item[]");
        SourceInitialized += (_, _) =>
        {
            Native.MakeNonActivating(this);
            ApplyCapturable();
        };
        Deactivated += (_, _) => ExitJotInput(restoreForeground: false);
        Header.MouseLeftButtonDown += (_, e) =>
        {
            ExitJotInput(restoreForeground: false);
            if (e.ButtonState == MouseButtonState.Pressed) DragMove();
        };
        SubBar.SizeChanged += (_, _) => FitSubBar();
        // A single recognition/translation update can raise both events. Sync the latest
        // stream only once after higher-priority input has been processed.
        model.LineChanged += _ => QueueLineSync();
        model.Store.Changed += QueueLineSync;
        model.Subtitle += OnSubtitle;
        model.StateChanged += RenderTranslate;
        clock.Tick += (_, _) => Tick();
        RenderTranslate();
    }

    private void LanguageChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        OnLine("");
    }

    private void RenderTranslate()
    {
        RenderListening();
        TranslateSwitch.IsChecked = model.Settings.TranslationOn;
        OnLine("");
    }

    private void RenderListening()
    {
        PauseBtn.Visibility = model.IsListening ? Visibility.Visible : Visibility.Collapsed;
        if (!model.IsListening) return;
        UiText.Set(PauseBtn, "Content", () => model.IsPaused ? L.T("继续") : L.T("暂停"));
        ApplyPill(model.IsPaused ? PillState.Idle : PillState.Listening, model.IsPaused ? "已暂停" : "收听中", TranscriptExport.Clock(model.ElapsedSeconds));
        if (model.IsPaused) LivePanel.Visibility = Visibility.Collapsed;
    }

    private void Pause_Click(object sender, RoutedEventArgs e) => model.SetPaused(!model.IsPaused);

    private void Translate_Click(object sender, RoutedEventArgs e) => model.SetTranslation(TranslateSwitch.IsChecked == true);

    public void ApplyCapturable()
    {
        var hidden = model.Settings.HideFromCaptures;
        RenderPrivacyToggle(hidden, Native.SetCapturable(this, !hidden));
        FitSubBar();
    }

    private void Privacy_Click(object sender, RoutedEventArgs e)
    {
        model.Settings.HideFromCaptures = !model.Settings.HideFromCaptures;
        model.SaveSettings();
        ((App)Application.Current).SyncCapturable();
    }

    private static readonly Brush PrivacyOnBg = FrozenA(0x18, 0x00, 0x7A, 0xFF);
    private static readonly Brush PrivacyOnBorder = FrozenA(0x4A, 0x00, 0x7A, 0xFF);
    private static readonly Brush PrivacyOnFg = FrozenA(0xFF, 0x00, 0x66, 0xE0);
    private static readonly Brush PrivacyOffBg = FrozenA(0x0D, 0x16, 0x28, 0x4C);
    private static readonly Brush PrivacyOffBorder = FrozenA(0x1E, 0x16, 0x28, 0x4C);
    private static readonly Brush PrivacyOffFg = FrozenA(0xFF, 0x6B, 0x72, 0x80);

    private void RenderPrivacyToggle(bool hidden, bool applied = true)
    {
        var protectedNow = hidden && applied;
        PrivacyBtn.Background = protectedNow ? PrivacyOnBg : PrivacyOffBg;
        PrivacyBtn.BorderBrush = protectedNow ? PrivacyOnBorder : PrivacyOffBorder;
        UiText.Set(SharedText, "Text", () => L.T(Native.CaptureStatus(hidden, applied)));
        var fg = !applied ? Theme.Danger : protectedNow ? PrivacyOnFg : PrivacyOffFg;
        SharedText.Foreground = fg;
        EyeContour.Stroke = fg;
        EyePupil.Fill = fg;
        EyeSlash.Stroke = fg;
        EyeSlash.Visibility = protectedNow ? Visibility.Visible : Visibility.Collapsed;
        UiText.Set(PrivacyBtn, "ToolTip", () => L.T(!applied ? "系统未确认共享设置，请先检查共享画面。"
            : hidden ? "已开启防共享，点击允许共享此窗口。" : "共享时此窗口可见，点击开启防共享。"));
    }

    private void FitSubBar()
    {
        if (SubBar.ActualWidth <= 0) return;
        // Drop the line count before hiding the only privacy warning on a narrow panel.
        LinesCountText.Visibility = SubBar.ActualWidth < 310 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void PlaceTopRight()
    {
        var area = SystemParameters.WorkArea;
        Height = Math.Min(Height, area.Height - 48);
        Left = area.Right - Width - 24;
        Top = area.Top + 24;
    }

    private bool HasRejectedJot => sessionId != null && model.RejectedMemo(sessionId, AppModel.QuickDraft) != null;

    internal bool CanStartNextMeeting()
    {
        if (!HasRejectedJot) return true;
        Show();
        if (!Dialog.Confirm(this, L.T("有一条速记未保存"), L.T("取消可返回原会议重试或复制速记。继续将丢弃本条速记。"),
                L.T("丢弃并继续"), danger: true, defaultCancel: true)) return false;
        QuickJotBox.Clear();
        return true;
    }

    public void ShowReady()
    {
        if (HasRejectedJot) { Show(); return; }
        var first = !placed;
        if (first)
        {
            PlaceTopRight();
            placed = true;
        }
        RenderFrom();
        ReadyPanel.Visibility = Visibility.Visible;
        SubBar.Visibility = Visibility.Collapsed;
        LinesScroll.Visibility = Visibility.Hidden;
        QuickJotDock.Visibility = Visibility.Collapsed;
        ExitJotInput(restoreForeground: false);
        ApplyPill(PillState.Idle, "未开始", DateTime.Now.ToString("HH:mm"));
        clock.Stop();
        StopBtn.Visibility = Visibility.Collapsed;
        StartBtn.Visibility = Visibility.Collapsed;
        EndBanner.Visibility = Visibility.Collapsed;
        var wasVisible = IsVisible;
        Show();
        if (first) PlaceTopRight();
        if (!wasVisible) Motion.PopIn(PanelShell, offsetY: -10, fromScale: 0.97, ms: 230);
    }

    private void RenderFrom() =>
        ReadyText.Text = model.Settings.ListenMic
            ? $"点「开始收听」后，{Brand.Name}会同时收听电脑里的声音和你的麦克风，实时转写并区分发言人。"
            : $"点「开始收听」后，{Brand.Name}会开始收听电脑里的声音，实时转写并区分发言人。";

    private async void Start_Click(object sender, RoutedEventArgs e)
    {
        if (model.IsListening) return;
        await ((App)Application.Current).ToggleListening();
    }

    public void ShowNoFocus()
    {
        ReadyPanel.Visibility = Visibility.Collapsed;
        SubBar.Visibility = Visibility.Visible;
        StartBtn.Visibility = Visibility.Collapsed;
        LinesScroll.Visibility = Visibility.Visible;
        QuickJotDock.Visibility = Visibility.Visible;
        var first = !placed;
        if (first)
        {
            PlaceTopRight();
            placed = true;
        }
        if (model.LiveSessionId != sessionId)
        {
            sessionId = model.LiveSessionId;
            lines.Clear();
            QuickJotBox.Text = "";
            UiText.Set(EmptyHint, "Text", () => L.T("电脑里有人说话时，实时听记会一句句出现在这里。"));
            UpdateLineCount();
            LivePanel.Visibility = Visibility.Collapsed;
            EndBanner.Visibility = Visibility.Collapsed;
        }
        UpdateQuickJotClock();
        RenderListening();
        StopBtn.Visibility = Visibility.Visible;
        clock.Start();
        var wasVisible = IsVisible;
        Show();
        if (first) PlaceTopRight();
        if (!wasVisible) Motion.PopIn(PanelShell, offsetY: -10, fromScale: 0.97, ms: 230);
    }

    /// Developer snapshot: explicitly preview the share-visible state.
    public void Preview(string id)
    {
        sessionId = id;
        ReadyPanel.Visibility = Visibility.Collapsed;
        SubBar.Visibility = Visibility.Visible;
        LinesScroll.Visibility = Visibility.Visible;
        QuickJotDock.Visibility = Visibility.Visible;
        if (model.Store.Snapshot(id) is { } s) LineVM.SyncLiveStream(lines, s, model.Settings.TranslationOn, model.Meeting is { } m ? m.Shown : null);
        EmptyHint.Visibility = lines.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateLineCount();
        UpdateQuickJotClock();
        ApplyPill(PillState.Listening, "收听中", "00:58");
        RenderPrivacyToggle(hidden: false);
    }

    /// Developer snapshot: preview the same panel with protection enabled.
    public void PreviewShared()
    {
        RenderPrivacyToggle(hidden: true);
        UpdateLayout();
        FitSubBar();
    }

    private enum PillState { Listening, Idle, Saved }

    private static readonly Brush ListeningBg = FrozenA(0xFA, 0xFF, 0xFF, 0xFF);
    private static readonly Brush ListeningBorder = FrozenA(0x38, 0xD9, 0x2D, 0x20);
    private static readonly Brush ListeningText = FrozenA(0xFF, 0xC8, 0x28, 0x1D);
    private static readonly Brush ListeningDot = FrozenA(0xFF, 0xD9, 0x2D, 0x20);
    private static readonly Brush ListeningHalo = FrozenA(0x2E, 0xD9, 0x2D, 0x20);

    private static readonly Brush IdleBg = FrozenA(0xE0, 0xFF, 0xFF, 0xFF);
    private static readonly Brush IdleBorder = FrozenA(0x22, 0x16, 0x28, 0x4C);
    private static readonly Brush IdleDot = FrozenA(0xFF, 0x94, 0x9E, 0xB2);
    private static readonly Brush IdleHalo = FrozenA(0x24, 0x94, 0x9E, 0xB2);

    private static readonly Brush SavedBg = FrozenA(0xF5, 0xF2, 0xFD, 0xF5);
    private static readonly Brush SavedBorder = FrozenA(0x38, 0x16, 0xA3, 0x4A);
    private static readonly Brush SavedText = FrozenA(0xFF, 0x15, 0x80, 0x3D);
    private static readonly Brush SavedDot = FrozenA(0xFF, 0x16, 0xA3, 0x4A);
    private static readonly Brush SavedHalo = FrozenA(0x2A, 0x16, 0xA3, 0x4A);

    private void ApplyPill(PillState state, string text, string? clockValue)
    {
        UiText.Set(StateText, "Text", () => L.T(text));
        switch (state)
        {
            case PillState.Listening:
                OnAirPill.Background = ListeningBg;
                OnAirPill.BorderBrush = ListeningBorder;
                StateText.Foreground = ListeningText;
                LiveDot.Fill = ListeningDot;
                LiveDotHalo.Fill = ListeningHalo;
                LiveDotHost.Visibility = Visibility.Visible;
                break;
            case PillState.Saved:
                OnAirPill.Background = SavedBg;
                OnAirPill.BorderBrush = SavedBorder;
                StateText.Foreground = SavedText;
                LiveDot.Fill = SavedDot;
                LiveDotHalo.Fill = SavedHalo;
                LiveDotHost.Visibility = Visibility.Visible;
                break;
            default:
                OnAirPill.Background = IdleBg;
                OnAirPill.BorderBrush = IdleBorder;
                StateText.Foreground = Theme.Grey;
                LiveDot.Fill = IdleDot;
                LiveDotHalo.Fill = IdleHalo;
                LiveDotHost.Visibility = Visibility.Visible;
                break;
        }
        var hasClock = !string.IsNullOrWhiteSpace(clockValue);
        ClockDivider.Visibility = hasClock ? Visibility.Visible : Visibility.Collapsed;
        ClockText.Visibility = hasClock ? Visibility.Visible : Visibility.Collapsed;
        if (hasClock) ClockText.Text = clockValue!;
    }

    private static Brush FrozenA(byte a, byte r, byte g, byte b)
    {
        var x = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        x.Freeze();
        return x;
    }

    public void OnStopped()
    {
        clock.Stop();
        if (ReadyPanel.Visibility == Visibility.Visible || sessionId == null) return;
        RenderSaveState(sessionId);
        StopBtn.Visibility = Visibility.Collapsed;
        StartBtn.Visibility = Visibility.Visible;
        LivePanel.Visibility = Visibility.Collapsed;
        EndBanner.Visibility = Visibility.Collapsed;
        var kept = model.Store.Get(sessionId) != null || HasRejectedJot;
        QuickJotDock.Visibility = kept ? Visibility.Visible : Visibility.Collapsed;
        if (kept) UpdateQuickJotClock();
        else ExitJotInput(restoreForeground: false);
    }

    private void RenderSaveState(string id)
    {
        var s = model.Store.Get(id);
        var status = model.RecordingFor(id);
        var label = status switch
        {
            RecordingStatus.Failed => "原声录制异常",
            RecordingStatus.RetryPending => "原声待恢复",
            _ when s == null => "无内容，未保存",
            _ when model.Store.HasFailedSave(id) => "记录待保存",
            _ when model.HasRejectedMemo(id) => "有手记尚未保存",
            RecordingStatus.Saving => "正在保存原声",
            _ when !s.HasContent => s.HasAudio ? "原声已保存" : "无内容，未保存",
            _ => "已保存",
        };
        ApplyPill(label is "已保存" or "原声已保存" ? PillState.Saved : PillState.Idle, label, null);
        if (lines.Count == 0) UiText.Set(EmptyHint, "Text", () => L.T(s == null ? "本场没有可保留的内容。"
            : s.HasAudio ? "本场没有转写内容，可在会议记录中回放原声。" : "本场没有转写内容。"));
    }

    private void Tick()
    {
        ClockText.Text = TranscriptExport.Clock(model.ElapsedSeconds);
        UpdateQuickJotClock();
        if (pending != null)
        {
            var left = Math.Max(0, (int)(pending.Deadline - DateTime.Now).TotalSeconds);
            var why = pending.Reason is MeetingEndWatch.Reason.AppLeft a ? L.F("看起来 {0} 的会议已经结束", a.Name) : L.T("已经有一阵没人说话了");
            UiText.Set(EndText, "Text", () => L.F("{0}，{1} 秒后自动结束本场记录。", why, left));
        }
    }

    private void UpdateQuickJotClock()
    {
        if (QuickJotClock == null) return;
        if (sessionId != null && model.Store.Get(sessionId) is { } s)
        {
            QuickJotClock.Text = model.IsListening
                ? NotesPrompt.ClockAt(s.StartedAt.ToLocalTime(), model.ElapsedSeconds)
                : L.T("补充");
        }
        else
        {
            QuickJotClock.Text = DateTime.Now.ToString("HH:mm");
        }
    }

    private void EnterJotInput()
    {
        if (!jotInputActive)
        {
            jotPrevForeground = Native.BeginFloatingInput(this);
            jotInputActive = true;
        }
        QuickJotFrame.BorderBrush = JotFrameFocusBorder;
        QuickJotFocusHint.Visibility = Visibility.Visible;
        QuickJotBox.Focus();
        Keyboard.Focus(QuickJotBox);
    }

    private void ExitJotInput(bool restoreForeground)
    {
        var prev = jotPrevForeground;
        jotPrevForeground = IntPtr.Zero;
        if (jotInputActive)
        {
            jotInputActive = false;
            QuickJotFrame.BorderBrush = JotFrameIdleBorder;
            QuickJotFocusHint.Visibility = Visibility.Collapsed;
            Keyboard.ClearFocus();
            Native.EndFloatingInput(this, restoreForeground ? prev : IntPtr.Zero);
        }
        else if (restoreForeground && prev != IntPtr.Zero)
        {
            Native.EndFloatingInput(this, prev);
        }
    }

    private void QuickJotFrame_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject d && FindAncestorButton(d) != null) return;
        EnterJotInput();
    }

    private void QuickJotBox_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!jotInputActive) EnterJotInput();
    }

    private static System.Windows.Controls.Button? FindAncestorButton(DependencyObject? d)
    {
        while (d != null)
        {
            if (d is System.Windows.Controls.Button b) return b;
            d = VisualTreeHelper.GetParent(d);
        }
        return null;
    }

    private void QuickJotBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        var text = QuickJotBox.Text;
        if (sessionId is { } id)
        {
            model.TrackMemoDraft(id, AppModel.QuickDraft, text);
            if (string.IsNullOrWhiteSpace(text)) QuickJotError.Visibility = Visibility.Collapsed;
        }
        QuickJotPlaceholder.Visibility = string.IsNullOrEmpty(text) ? Visibility.Visible : Visibility.Collapsed;
        QuickJotSendBtn.IsEnabled = !string.IsNullOrWhiteSpace(text) && sessionId != null;
    }

    private void QuickJotBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            ExitJotInput(restoreForeground: true);
            return;
        }
        if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift)
        {
            e.Handled = true;
            var caret = QuickJotBox.CaretIndex;
            QuickJotBox.Text = QuickJotBox.Text.Insert(caret, Environment.NewLine);
            QuickJotBox.CaretIndex = caret + Environment.NewLine.Length;
            return;
        }
        if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None)
        {
            e.Handled = true;
            SubmitQuickJot(restoreFocus: true);
        }
    }

    private void QuickJotSend_Click(object sender, RoutedEventArgs e) => SubmitQuickJot(restoreFocus: true);

    private void SubmitQuickJot(bool restoreFocus)
    {
        if (sessionId is not { } id) return;
        var text = QuickJotBox.Text.Trim();
        if (text.Length == 0)
        {
            if (restoreFocus) ExitJotInput(restoreForeground: true);
            return;
        }
        double? atSec = model.IsListening && model.LiveSessionId == id ? model.ElapsedSeconds : null;
        if (model.RejectedMemo(id, AppModel.QuickDraft) is { } draft && (draft.Attempted || atSec == null)) atSec = draft.Time;
        var saved = model.Store.AddUserNote(id, text, atSec);
        if (saved == null)
        {
            model.SetRejectedMemo(id, AppModel.QuickDraft, QuickJotBox.Text, atSec);
            QuickJotError.Visibility = Visibility.Visible;
            return;
        }
        QuickJotBox.Text = "";
        OnLine(id);
        LinesScroll.ScrollToEnd();
        if (restoreFocus) ExitJotInput(restoreForeground: true);
    }

    public void ShowEndPending(MeetingEndWatch.Pending? p)
    {
        pending = p;
        EndBanner.Visibility = p == null ? Visibility.Collapsed : Visibility.Visible;
        Tick();
    }

    /// A click on a speaker's name: name them for the whole meeting.
    private void Who_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: LineVM { Renamable: true } vm } chip || sessionId is not { } id) return;
        e.Handled = true;
        var number = vm.Number!.Value;
        var voice = vm.Voice!.Value;
        var current = vm.HasName ? vm.Who : "";
        var at = chip.PointToScreen(new Point(0, chip.ActualHeight + 2));
        if (PresentationSource.FromVisual(this)?.CompositionTarget is { } target) at = target.TransformFromDevice.Transform(at);
        SpeakerNameWindow.Ask(at, number, current, name =>
        {
            model.RenameVoice(id, voice, name);
            if (model.Store.Snapshot(id) is { } s) LineVM.SyncLiveStream(lines, s, model.Settings.TranslationOn, model.Meeting is { } m ? m.Shown : null);
        }, hideFromCaptures: model.Settings.HideFromCaptures);
    }

    private int lineSyncQueued;
    private void QueueLineSync()
    {
        if (Interlocked.Exchange(ref lineSyncQueued, 1) != 0) return;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, new Action(() =>
        {
            Interlocked.Exchange(ref lineSyncQueued, 0);
            OnLine("");
        }));
    }

    private void OnLine(string id)
    {
        if (sessionId == null) return;
        var atBottom = LinesScroll.VerticalOffset >= LinesScroll.ScrollableHeight - 30;
        if (model.Store.Snapshot(sessionId) is { } s) LineVM.SyncLiveStream(lines, s, model.Settings.TranslationOn, model.Meeting is { } m ? m.Shown : null);
        else if (!model.IsListening && !HasRejectedJot)
        {
            // The user can delete the meeting while its stopped panel is still open.
            lines.Clear();
            QuickJotBox.Clear();
            QuickJotError.Visibility = QuickJotDock.Visibility = Visibility.Collapsed;
        }
        EmptyHint.Visibility = lines.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateLineCount();
        UpdateQuickJotClock();
        if (!model.IsListening && StartBtn.Visibility == Visibility.Visible) RenderSaveState(sessionId);
        if (atBottom) LinesScroll.ScrollToEnd();
    }

    private void UpdateLineCount()
    {
        var noteCount = lines.Count(x => x.IsUserNote);
        var lineCount = lines.Count - noteCount;
        if (lineCount == 0 && noteCount == 0) { LinesCountText.Text = ""; return; }
        var parts = new List<string>(2);
        if (lineCount > 0) parts.Add($"{lineCount} 句");
        if (noteCount > 0) parts.Add($"{noteCount} 条速记");
        LinesCountText.Text = "· " + string.Join(" · ", parts);
    }

    private void OnSubtitle(MeetingController.Subtitle s)
    {
        if (!IsVisible || model.IsPaused) return;
        if (s.Live)
        {
            var atBottom = LinesScroll.VerticalOffset >= LinesScroll.ScrollableHeight - 30;
            LivePanel.Visibility = Visibility.Visible;
            EmptyHint.Visibility = Visibility.Collapsed;
            LiveSrc.Text = s.Partial;
            LiveDst.Text = model.Settings.TranslationOn ? s.PartialTranslation : "";
            LiveDst.Visibility = LiveDst.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            UiText.Set(LiveWho, "Text", () => L.T("正在说…"));
            if (atBottom) LinesScroll.ScrollToEnd();
        }
        else
        {
            LivePanel.Visibility = Visibility.Collapsed;
        }
    }

    private async void Stop_Click(object sender, RoutedEventArgs e)
    {
        if (model.IsListening) await ((App)Application.Current).ToggleListening();
    }

    private void Hide_Click(object sender, RoutedEventArgs e)
    {
        ExitJotInput(restoreForeground: false);
        Hide();
        if (model.IsListening) ((App)Application.Current).PanelHidden();
    }

    private void KeepGoing_Click(object sender, RoutedEventArgs e)
    {
        model.KeepGoing();
        ShowEndPending(null);
    }
}
